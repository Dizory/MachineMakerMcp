use crate::Fallible;
use solidcore_record::step::product::{Colour, ProductStructure, Side};
use solidcore_step::{
    material,
    p21::{Exchange, Param},
};
use std::collections::{BTreeMap, HashMap, HashSet};

pub fn read(exchange: &Exchange, structure: &ProductStructure) -> Fallible<Vec<u8>> {
    // Resolve only context references that identify a specific occurrence or mapped item.
    let mut contexts = HashMap::new();
    for occurrence in &structure.occurrences {
        contexts.insert(occurrence.entity, occurrence.entity);
    }
    for rep in &structure.representations {
        for item in &rep.items {
            if matches!(
                item.kind,
                solidcore_record::step::product::ItemKind::Mapped { .. }
            ) {
                contexts.insert(item.entity, item.entity);
            }
        }
    }
    for (&id, entity) in &exchange.entities {
        if entity.name() == "PRODUCT_DEFINITION_SHAPE"
            && let Some(scope) = entity.params().get(2).and_then(Param::as_ref_id)
            && contexts.contains_key(&scope)
        {
            contexts.insert(id, scope);
        }
    }
    for (&id, entity) in &exchange.entities {
        if entity.name() == "CONTEXT_DEPENDENT_SHAPE_REPRESENTATION"
            && let Some(shape) = entity.params().get(1).and_then(Param::as_ref_id)
            && let Some(&scope) = contexts.get(&shape)
        {
            contexts.insert(id, scope);
        }
    }

    let mut resolved = Vec::new();
    let mut overridden = HashSet::new();
    for style in &structure.styles {
        let entity = exchange.get(style.entity).ok_or("missing styled item")?;
        let mut scope = None;
        let mut unresolved = false;
        if let Some(assignments) = entity.params().get(1).and_then(Param::as_list) {
            for id in assignments.iter().filter_map(Param::as_ref_id) {
                let Some(assignment) = exchange.get(id) else {
                    continue;
                };
                if assignment.name() != "PRESENTATION_STYLE_BY_CONTEXT" {
                    continue;
                }
                let candidate = assignment
                    .params()
                    .get(1)
                    .and_then(Param::as_ref_id)
                    .and_then(|id| contexts.get(&id))
                    .copied();
                if candidate.is_none() || scope.is_some() && scope != candidate {
                    unresolved = true;
                }
                scope = candidate;
            }
        }
        if unresolved
            || scope.is_none() && entity.name() == "CONTEXT_DEPENDENT_OVER_RIDING_STYLED_ITEM"
        {
            continue;
        }
        if let Some(id) = style.overrides {
            overridden.insert((scope, style.item, id));
        }
        resolved.push((scope, style));
    }

    let mut colors = BTreeMap::new();
    let mut transparencies = BTreeMap::new();
    let mut occurrences = BTreeMap::<u64, BTreeMap<u64, serde_json::Value>>::new();
    for (scope, style) in resolved {
        if overridden.contains(&(scope, style.item, style.entity)) {
            continue;
        }
        for surface in &style.surface {
            if surface.side == Side::Negative {
                continue;
            }
            let color = [&surface.rendering, &surface.fill]
                .iter()
                .find_map(|value| match value {
                    Some(Colour::Rgb { rgb, .. })
                    | Some(Colour::PreDefined { rgb: Some(rgb), .. })
                        if rgb.iter().all(|v| (0.0..=1.0).contains(v)) =>
                    {
                        Some(*rgb)
                    }
                    _ => None,
                });
            let transparency = surface.transparency.filter(|v| (0.0..=1.0).contains(v));
            if color.is_none() && transparency.is_none() {
                continue;
            }
            if let Some(scope) = scope {
                occurrences.entry(scope).or_default().insert(
                    style.item,
                    serde_json::json!({"color":color,"transparency":transparency}),
                );
            } else {
                if let Some(color) = color {
                    colors.insert(style.item, color);
                }
                if let Some(transparency) = transparency {
                    transparencies.insert(style.item, transparency);
                }
            }
            break;
        }
    }
    if colors.len() + transparencies.len() + occurrences.values().map(BTreeMap::len).sum::<usize>()
        > 100_000
    {
        return Err("too many surface styles".into());
    }

    let mut materials = Vec::new();
    let mut links = 0usize;
    for stated in material::read(exchange) {
        let (definition, items) = match stated.target {
            material::Target::Definition(id) => (id, Vec::new()),
            material::Target::Items { definition, items } => (definition.unwrap_or(0), items),
        };
        links += items.len();
        if links > 100_000
            || materials.len() >= 4096
            || stated.name.as_ref().is_some_and(|s| s.len() > 1024)
        {
            return Err("too many material data".into());
        }
        materials.push(
            serde_json::json!({"definition":definition,"items":items,"name":stated.name,
           "densityGcm3":stated.density.filter(|d| d.is_finite() && *d > 0.0)}),
        );
    }
    serde_json::to_vec(
        &serde_json::json!({"colors":colors,"transparencies":transparencies,
        "occurrences":occurrences,"materials":materials}),
    )
    .map_err(|e| e.to_string())
}
