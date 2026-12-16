use crate::Fallible;
use solidcore_record::step::product::{Colour, ProductStructure, Side};
use solidcore_step::{material, p21::Exchange};
use std::collections::{BTreeMap, HashSet};

// Keep styles separate from topology. A face style wins over a body style.
// A negative-side-only style cannot describe the outside of an oriented solid.
pub fn read(exchange: &Exchange, structure: &ProductStructure) -> Fallible<Vec<u8>> {
    let overridden: HashSet<_> = structure
        .styles
        .iter()
        .filter_map(|s| s.overrides)
        .collect();
    let mut colors = BTreeMap::new();
    for style in &structure.styles {
        if overridden.contains(&style.entity) {
            continue;
        }
        for surface in &style.surface {
            if surface.side == Side::Negative {
                continue;
            }
            let rgb = match surface.rendering.as_ref().or(surface.fill.as_ref()) {
                Some(Colour::Rgb { rgb, .. }) | Some(Colour::PreDefined { rgb: Some(rgb), .. }) => {
                    *rgb
                }
                _ => continue,
            };
            if rgb.iter().all(|v| (0.0..=1.0).contains(v)) {
                colors.insert(style.item, rgb);
                break;
            }
        }
        if colors.len() > 100_000 {
            return Err("too many surface styles".into());
        }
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
    serde_json::to_vec(&serde_json::json!({"colors":colors,"materials":materials}))
        .map_err(|e| e.to_string())
}
