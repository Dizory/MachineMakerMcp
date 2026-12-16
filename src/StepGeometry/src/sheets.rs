use std::collections::BTreeSet;

use solidcore_step::p21::{Exchange, Param};

use crate::Fallible;

/// The tessellator reads a sheet as an open shell. A connected face set in a
/// face-based model has the same face-list layout, without a solid interior.
pub(crate) fn normalize(exchange: &mut Exchange) -> Fallible<()> {
    let mut models = Vec::new();
    let mut sets = BTreeSet::new();
    for (&id, entity) in &exchange.entities {
        if entity.name() != "FACE_BASED_SURFACE_MODEL" {
            continue;
        }
        let components = face_list(entity.params())
            .ok_or_else(|| format!("face-based surface model #{id} has no face sets"))?;
        let mut unique = BTreeSet::new();
        for component in components {
            let set_id = component
                .as_ref_id()
                .filter(|id| unique.insert(*id))
                .ok_or_else(|| format!("invalid or repeated face set in model #{id}"))?;
            let set = exchange
                .get(set_id)
                .filter(|set| set.name() == "CONNECTED_FACE_SET")
                .ok_or_else(|| format!("#{set_id} is not a CONNECTED_FACE_SET"))?;
            let faces = face_list(set.params())
                .ok_or_else(|| format!("connected face set #{set_id} has no faces"))?;
            if !faces.iter().all(|face| {
                face.as_ref_id()
                    .and_then(|id| exchange.get(id))
                    .is_some_and(|face| {
                        matches!(
                            face.name(),
                            "ADVANCED_FACE" | "FACE_SURFACE" | "FACE" | "ORIENTED_FACE"
                        )
                    })
            }) {
                return Err(format!("invalid face in connected face set #{set_id}"));
            }
            sets.insert(set_id);
        }
        models.push(id);
    }
    for id in models {
        exchange.entities.get_mut(&id).unwrap().records[0].name =
            "SHELL_BASED_SURFACE_MODEL".into();
    }
    for id in sets {
        exchange.entities.get_mut(&id).unwrap().records[0].name = "OPEN_SHELL".into();
    }
    Ok(())
}

fn face_list(params: &[Param]) -> Option<&[Param]> {
    params.get(1)?.as_list().filter(|items| !items.is_empty())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{append_mesh, assembly};

    #[test]
    fn face_based_sheet_keeps_source_ids_and_tessellates() {
        let mut exchange = solidcore_step::p21::parse(
            r#"ISO-10303-21;
HEADER; FILE_DESCRIPTION(('Sheet'),'2;1'); ENDSEC;
DATA;
#1=CARTESIAN_POINT('',(0.,0.,0.));
#2=CARTESIAN_POINT('',(10.,0.,0.));
#3=CARTESIAN_POINT('',(0.,10.,0.));
#4=POLY_LOOP('',(#1,#2,#3));
#5=FACE_OUTER_BOUND('',#4,.T.);
#6=FACE('',(#5));
#7=CONNECTED_FACE_SET('',(#6));
#8=FACE_BASED_SURFACE_MODEL('Sheet',(#7));
#9=(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT(.MILLI.,.METRE.));
#10=(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNIT_ASSIGNED_CONTEXT((#9)) REPRESENTATION_CONTEXT('','3D'));
#11=MANIFOLD_SURFACE_SHAPE_REPRESENTATION('Sheet',(#8),#10);
ENDSEC; END-ISO-10303-21;"#,
        )
        .unwrap();
        normalize(&mut exchange).unwrap();
        let structure = solidcore_record::step::product::read(&exchange).unwrap();
        let parts = assembly::read(&exchange, &structure).unwrap();
        assert_eq!(parts.len(), 1);
        assert_eq!(parts[0].bodies.len(), 1);
        let mut facets = Vec::new();
        append_mesh(&exchange, parts[0].bodies[0], &mut facets).unwrap();
        assert_eq!(facets.len(), 1);
        assert_eq!((facets[0].body, facets[0].face), (8, 6));
    }

    #[test]
    fn directly_listed_open_shell_is_a_body() {
        let exchange = solidcore_step::p21::parse(
            r#"ISO-10303-21;
HEADER; FILE_DESCRIPTION(('Sheet'),'2;1'); ENDSEC;
DATA;
#1=CARTESIAN_POINT('',(0.,0.,0.));
#2=CARTESIAN_POINT('',(10.,0.,0.));
#3=CARTESIAN_POINT('',(0.,10.,0.));
#4=POLY_LOOP('',(#1,#2,#3));
#5=FACE_OUTER_BOUND('',#4,.T.);
#6=FACE('',(#5));
#7=OPEN_SHELL('',(#6));
#8=(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT(.MILLI.,.METRE.));
#9=(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNIT_ASSIGNED_CONTEXT((#8)) REPRESENTATION_CONTEXT('','3D'));
#10=SHAPE_REPRESENTATION('Sheet',(#7),#9);
ENDSEC; END-ISO-10303-21;"#,
        ).unwrap();
        let structure = solidcore_record::step::product::read(&exchange).unwrap();
        let parts = assembly::read(&exchange, &structure).unwrap();
        let mut facets = Vec::new();
        append_mesh(&exchange, parts[0].bodies[0], &mut facets).unwrap();
        assert_eq!(facets.len(), 1);
        assert_eq!((facets[0].body, facets[0].face), (7, 6));
    }

    #[test]
    fn directly_listed_closed_shell_is_a_body() {
        let exchange = solidcore_step::p21::parse(
            r#"ISO-10303-21;
HEADER; FILE_DESCRIPTION(('Sheet'),'2;1'); ENDSEC;
DATA;
#1=CARTESIAN_POINT('',(0.,0.,0.));
#2=CARTESIAN_POINT('',(10.,0.,0.));
#3=CARTESIAN_POINT('',(0.,10.,0.));
#4=POLY_LOOP('',(#1,#2,#3));
#5=FACE_OUTER_BOUND('',#4,.T.);
#6=FACE('',(#5));
#7=CLOSED_SHELL('',(#6,#15,#18,#21));
#12=CARTESIAN_POINT('',(0.,0.,10.));
#13=POLY_LOOP('',(#2,#1,#12));
#14=FACE_OUTER_BOUND('',#13,.T.);
#15=FACE('',(#14));
#16=POLY_LOOP('',(#3,#2,#12));
#17=FACE_OUTER_BOUND('',#16,.T.);
#18=FACE('',(#17));
#19=POLY_LOOP('',(#1,#3,#12));
#20=FACE_OUTER_BOUND('',#19,.T.);
#21=FACE('',(#20));
#8=(LENGTH_UNIT() NAMED_UNIT(*) SI_UNIT(.MILLI.,.METRE.));
#9=(GEOMETRIC_REPRESENTATION_CONTEXT(3) GLOBAL_UNIT_ASSIGNED_CONTEXT((#8)) REPRESENTATION_CONTEXT('','3D'));
#10=SHAPE_REPRESENTATION('Sheet',(#7),#9);
ENDSEC; END-ISO-10303-21;"#,
        ).unwrap();
        let structure = solidcore_record::step::product::read(&exchange).unwrap();
        let parts = assembly::read(&exchange, &structure).unwrap();
        let mut facets = Vec::new();
        append_mesh(&exchange, parts[0].bodies[0], &mut facets).unwrap();
        assert_eq!(facets.len(), 4);
        assert!(facets.iter().all(|facet| facet.body == 7));
        let faces = facets.iter().map(|facet| facet.face).collect::<BTreeSet<_>>();
        assert_eq!(faces, BTreeSet::from([6, 15, 18, 21]));
    }
}
