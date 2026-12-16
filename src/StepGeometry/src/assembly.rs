use std::collections::{BTreeSet, HashMap, HashSet};

use solidcore::geom::step_matrix::{
    IDENTITY, Matrix4, concat, frame_matrix, inverse, operator_matrix,
};
use solidcore_record::step::product::{
    self, Frame, ItemKind, Occurrence, ProductStructure, Transformation,
};
use solidcore_step::p21::{Exchange, Param};
use solidcore_step::{topology, units};

use crate::{Fallible, MAX_PARTS, MAX_PATH, determinant};

#[derive(Clone, Copy)]
pub(crate) struct Body {
    pub entity: u64,
    pub context: Option<u64>,
    pub definition: u64,
    pub world: Matrix4,
}

pub(crate) struct Part {
    pub path: Vec<u8>,
    pub scopes: Vec<u64>,
    pub bodies: Vec<Body>,
}

pub(crate) fn read(exchange: &Exchange, structure: &ProductStructure) -> Fallible<Vec<Part>> {
    // The host also consumes the presentation styles of this structure.
    let mut walk = Walk::new(exchange, structure)?;
    if structure.definitions.is_empty() {
        walk.unowned()?;
    } else {
        walk.products()?;
    }
    for (&id, entity) in &exchange.entities {
        if topology::is_solid_item(entity.name()) && !walk.body_entities.contains(&id) {
            return Err(format!("body #{id} has no confirmed assembly placement"));
        }
    }
    if walk.parts.is_empty() {
        return Err("no tessellatable STEP occurrences".into());
    }
    Ok(walk.parts)
}

struct Walk<'a> {
    exchange: &'a Exchange,
    structure: &'a ProductStructure,
    plain_links: Vec<Vec<usize>>,
    validated_units: HashSet<u64>,
    body_entities: HashSet<u64>,
    mapped_visits: usize,
    parts: Vec<Part>,
}

impl<'a> Walk<'a> {
    fn new(exchange: &'a Exchange, structure: &'a ProductStructure) -> Fallible<Self> {
        let occurrence_links: HashSet<_> = structure
            .occurrences
            .iter()
            .flat_map(|o| o.placements.iter().copied())
            .collect();
        let mut plain_links = vec![Vec::new(); structure.representations.len()];
        for (index, link) in structure.links.iter().enumerate() {
            if occurrence_links.contains(&index) {
                continue;
            }
            if link.transformation.is_some() {
                return Err(format!(
                    "transformation #{} is not assigned to a product occurrence",
                    link.entity
                ));
            }
            plain_links[link.rep_1].push(link.rep_2);
            plain_links[link.rep_2].push(link.rep_1);
        }
        Ok(Self {
            exchange,
            structure,
            plain_links,
            validated_units: HashSet::new(),
            body_entities: HashSet::new(),
            mapped_visits: 0,
            parts: Vec::new(),
        })
    }

    fn products(&mut self) -> Fallible<()> {
        let instances = self.structure.instances()?;
        let mut children = vec![0; instances.len()];
        for instance in &instances {
            if let Some(parent) = instance.parent {
                children[parent] += 1;
            }
        }

        let mut world = Vec::with_capacity(instances.len());
        let mut paths: Vec<Vec<&str>> = Vec::with_capacity(instances.len());
        let mut closures = HashMap::new();
        let mut scopes = Vec::<Vec<u64>>::with_capacity(instances.len());
        for (index, instance) in instances.iter().enumerate() {
            let definition = &self.structure.definitions[instance.definition];
            let product = &self.structure.products[definition.product];
            let product_name = name(&product.name, name(&product.id, "Unnamed product"));
            let reps = closures
                .entry(instance.definition)
                .or_insert_with(|| self.closure(&definition.shapes));
            let mut path = Vec::new();
            let placement =
                if let (Some(parent), Some(occurrence)) = (instance.parent, instance.occurrence) {
                    path.clone_from(&paths[parent]);
                    let occurrence = &self.structure.occurrences[occurrence];
                    path.push(name(&occurrence.name, product_name));
                    concat(&self.occurrence_matrix(occurrence, reps)?, &world[parent])
                } else {
                    path.push(product_name);
                    IDENTITY
                };
            validate_transform(&placement)?;
            let before = self.parts.len();
            let mut scope = instance.parent.map(|parent| scopes[parent].clone()).unwrap_or_default();
            if let Some(index) = instance.occurrence {
                scope.push(self.structure.occurrences[index].entity);
            }
            self.representations(reps, placement, &path, &scope, 0)?;
            scopes.push(scope);
            for part in &mut self.parts[before..] {
                for body in &mut part.bodies {
                    body.definition = definition.entity;
                }
            }
            if self.parts.len() == before && children[index] == 0 {
                return Err(format!(
                    "leaf product definition #{} has no supported body",
                    definition.entity
                ));
            }
            world.push(placement);
            paths.push(path);
        }
        Ok(())
    }

    fn unowned(&mut self) -> Fallible<()> {
        let mapped: BTreeSet<_> = self
            .structure
            .maps
            .iter()
            .flat_map(|map| self.closure(&[map.representation]))
            .collect();
        let mut seen = mapped;
        for index in 0..self.structure.representations.len() {
            if seen.contains(&index) {
                continue;
            }
            let group = self.closure(&[index]);
            seen.extend(&group);
            let rep = &self.structure.representations[index];
            self.representations(&group, IDENTITY, &[name(&rep.name, "Unnamed part")], &[], 0)?;
        }
        // The product reader seeds its traversal with solid items. A loose
        // representation listing a shell directly is not such a seed.
        // Only look at representation items, never the shells inside a BREP.
        let visited: HashSet<_> = self.structure.representations.iter().map(|r| r.entity).collect();
        let mut loose = HashMap::new();
        let exchange = self.exchange;
        for (&id, entity) in &exchange.entities {
            if visited.contains(&id) || !entity.name().ends_with("SHAPE_REPRESENTATION") {
                continue;
            }
            let p = entity.params();
            let Some(items) = p.get(1).and_then(Param::as_list) else { continue };
            let context = p.get(2).and_then(Param::as_ref_id);
            let mut bodies = Vec::new();
            for item in items.iter().filter_map(Param::as_ref_id) {
                if !exchange.get(item).is_some_and(|s| shell_name(s.name())) {
                    continue;
                }
                self.validate_units(context)?;
                if let Some(previous) = loose.insert(item, context) {
                    if previous != context {
                        return Err(format!("shell #{item} has conflicting representation contexts"));
                    }
                    continue;
                }
                if !self.body_entities.insert(item) {
                    return Err(format!("shell #{item} has ambiguous placement"));
                }
                bodies.push(Body { entity: item, definition: 0, context, world: IDENTITY });
            }
            if !bodies.is_empty() {
                let label = p.first().and_then(Param::as_str).unwrap_or("");
                self.add_part(&[name(label, "Unnamed part")], &[], bodies)?;
            }
        }
        // Never label a body as millimetres when there is no length context.
        if self.parts.is_empty() {
            return Err("no representation with explicit length units".into());
        }
        Ok(())
    }

    fn closure(&self, seeds: &[usize]) -> BTreeSet<usize> {
        let mut seen = BTreeSet::new();
        let mut pending = seeds.to_vec();
        while let Some(index) = pending.pop() {
            if seen.insert(index) {
                pending.extend(&self.plain_links[index]);
            }
        }
        seen
    }

    fn representations(
        &mut self,
        reps: &BTreeSet<usize>,
        world: Matrix4,
        names: &[&str],
        scopes: &[u64],
        depth: usize,
    ) -> Fallible<()> {
        if depth > product::MAX_ASSEMBLY_DEPTH || self.mapped_visits >= product::MAX_VISITS {
            return Err("representation expansion exceeds the assembly limit".into());
        }
        self.mapped_visits += 1;
        let mut bodies = Vec::new();
        let mut contexts = HashMap::new();
        for &index in reps {
            let rep = &self.structure.representations[index];
            if rep
                .items
                .iter()
                .any(|item| matches!(item.kind, ItemKind::Body(_) | ItemKind::Mapped { .. })
                    || shell_item(&rep.kind, &item.kind))
            {
                self.validate_units(rep.context)?;
            }
            for item in &rep.items {
                match &item.kind {
                    ItemKind::Mapped { map, target } => {
                        let map = &self.structure.maps[*map];
                        let origin = matrix(&map.origin)?;
                        let origin = inverse(&origin).ok_or("singular mapped item origin")?;
                        let placed = concat(&concat(&origin, &matrix(target)?), &world);
                        validate_transform(&placed)?;
                        let group = self.closure(&[map.representation]);
                        let mapped = &self.structure.representations[map.representation];
                        let mut path = names.to_vec();
                        path.push(name(&item.name, name(&mapped.name, "Mapped item")));
                        let before = self.parts.len();
                        let mut scopes = scopes.to_vec();
                        scopes.push(item.entity);
                        self.representations(&group, placed, &path, &scopes, depth + 1)?;
                        if self.parts.len() == before {
                            return Err(format!(
                                "mapped item #{} has no supported body",
                                item.entity
                            ));
                        }
                    }
                    kind if matches!(kind, ItemKind::Body(_)) || shell_item(&rep.kind, kind) => {
                        if let Some(previous) = contexts.insert(item.entity, rep.context) {
                            if previous != rep.context {
                                return Err(format!(
                                    "body #{} has conflicting representation contexts",
                                    item.entity
                                ));
                            }
                        } else {
                            self.body_entities.insert(item.entity);
                            bodies.push(Body {
                                entity: item.entity,
                                definition: 0,
                                context: rep.context,
                                world,
                            });
                        }
                    }
                    ItemKind::Body(_) => unreachable!("body matched above"),
                    ItemKind::Other(kind) => {
                        if kind.contains("FACE_SET")
                            || kind.starts_with("TESSELLATED_")
                            || kind.ends_with("SURFACE_MODEL")
                        {
                            return Err(format!(
                                "unsupported representation item #{}, {kind}",
                                item.entity
                            ));
                        }
                    }
                }
            }
        }
        if !bodies.is_empty() {
            self.add_part(names, scopes, bodies)?;
        }
        Ok(())
    }

    fn occurrence_matrix(
        &self,
        occurrence: &Occurrence,
        child: &BTreeSet<usize>,
    ) -> Fallible<Matrix4> {
        let [index] = occurrence.placements.as_slice() else {
            return Err(format!(
                "occurrence #{} requires one explicit placement",
                occurrence.entity
            ));
        };
        let link = &self.structure.links[*index];
        let child_first = match (child.contains(&link.rep_1), child.contains(&link.rep_2)) {
            (true, false) => true,
            (false, true) => false,
            _ => {
                return Err(format!(
                    "ambiguous placement direction for occurrence #{}",
                    occurrence.entity
                ));
            }
        };
        let placed = match &link.transformation {
            None => IDENTITY,
            Some(Transformation::Frame(frame)) => matrix(frame)?,
            Some(Transformation::Items { item_1, item_2, .. }) => {
                let first = matrix(item_1)?;
                let second = matrix(item_2)?;
                concat(
                    &inverse(&first).ok_or("singular occurrence source frame")?,
                    &second,
                )
            }
        };
        if child_first {
            Ok(placed)
        } else {
            inverse(&placed).ok_or_else(|| "singular occurrence placement".into())
        }
    }

    fn validate_units(&mut self, context: Option<u64>) -> Fallible<()> {
        let id = context.ok_or("missing length context")?;
        if !self.validated_units.insert(id) {
            return Ok(());
        }
        let entity = self
            .exchange
            .get(id)
            .ok_or("missing representation context")?;
        let assigned = entity
            .record("GLOBAL_UNIT_ASSIGNED_CONTEXT")
            .ok_or("missing length units")?;
        let listed = assigned
            .first()
            .and_then(Param::as_list)
            .ok_or("invalid assigned units")?;
        let mut length = None;
        for unit in listed {
            let id = unit.as_ref_id().ok_or("invalid assigned unit reference")?;
            let unit = self.exchange.get(id).ok_or("missing assigned unit")?;
            if unit.has("LENGTH_UNIT") {
                let scale = units::length_mm(self.exchange, id)
                    .filter(|scale| scale.is_finite() && *scale > 0.0)
                    .ok_or("unresolved STEP length unit")?;
                if length
                    .replace(scale)
                    .is_some_and(|previous| previous != scale)
                {
                    return Err("conflicting STEP length units".into());
                }
            }
        }
        if length.is_none() {
            return Err("assigned STEP units have no length unit".into());
        }
        Ok(())
    }

    fn add_part(&mut self, names: &[&str], scopes: &[u64], bodies: Vec<Body>) -> Fallible<()> {
        if self.parts.len() == MAX_PARTS || bodies.len() > crate::MAX_TRIANGLES {
            return Err("too many parts or bodies".into());
        }
        if names.iter().map(|name| name.len()).sum::<usize>() > MAX_PATH {
            return Err("occurrence path exceeds 8192 bytes".into());
        }
        let path = serde_json::to_vec(names).map_err(|error| error.to_string())?;
        if path.len() > MAX_PATH {
            return Err("encoded occurrence path exceeds 8192 bytes".into());
        }
        self.parts.push(Part { path, scopes: scopes.to_vec(), bodies });
        Ok(())
    }
}

fn shell_item(representation: &str, item: &ItemKind) -> bool {
    representation.ends_with("SHAPE_REPRESENTATION")
        && matches!(item, ItemKind::Other(name) if shell_name(name))
}

fn shell_name(name: &str) -> bool {
    matches!(
        name,
        "OPEN_SHELL" | "ORIENTED_OPEN_SHELL" | "CLOSED_SHELL" | "ORIENTED_CLOSED_SHELL"
    )
}

fn name<'a>(preferred: &'a str, fallback: &'a str) -> &'a str {
    if preferred.trim().is_empty() {
        fallback
    } else {
        preferred
    }
}

fn matrix(frame: &Frame) -> Fallible<Matrix4> {
    let matrix = match frame {
        Frame::Placement(placement) => {
            frame_matrix(placement.origin, placement.axis, placement.ref_direction)
        }
        Frame::Operator(operator) => operator_matrix(
            operator.axis1,
            operator.axis2,
            operator.axis3,
            operator.origin,
            operator.scale,
            operator.scale2,
            operator.scale3,
        ),
    };
    matrix.ok_or_else(|| "invalid STEP frame".into())
}

fn validate_transform(matrix: &Matrix4) -> Fallible<()> {
    let det = determinant(matrix);
    if !det.is_finite() || det == 0.0 || matrix.iter().flatten().any(|entry| !entry.is_finite()) {
        return Err("non-finite or singular assembly placement".into());
    }
    Ok(())
}
