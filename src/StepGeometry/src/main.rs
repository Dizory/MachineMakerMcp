#![forbid(unsafe_code)]

mod appearance;
mod assembly;
mod sheets;

use std::fs::{File, OpenOptions};
use std::io::{self, BufWriter, Read, Write};
use std::process::ExitCode;

use solidcore::geom::step_matrix::Matrix4;
use solidcore_ops::pcurve::{self, EdgeUse, TrimFace, Trims};
use solidcore_record::brep::{Brep, Curve2};
use solidcore_step::{p21, topology, units};
use solidcore_tess::MeshTolerance;

type Fallible<T> = Result<T, String>;
type Point = [f64; 3];
type Triangle = [Point; 3];
struct Facet {
    points: Triangle,
    face: u64,
    body: u64,
    definition: u64,
}

const MAX_SOURCE: u64 = 512 * 1024 * 1024;
const MAX_PARTS: usize = 4096;
const MAX_PATH: usize = 8192;
const MAX_TRIANGLES: usize = 2_000_000;

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("STEP geometry: {error}");
            ExitCode::FAILURE
        }
    }
}

fn run() -> Fallible<()> {
    let mut bytes = Vec::new();
    let file = open_source().map_err(|error| error.to_string())?;
    file.take(MAX_SOURCE + 1)
        .read_to_end(&mut bytes)
        .map_err(|error| error.to_string())?;
    if bytes.is_empty() || bytes.len() as u64 > MAX_SOURCE {
        return Err("source must contain 1 byte to 512 MiB".into());
    }
    let text = std::str::from_utf8(&bytes).map_err(|error| error.to_string())?;
    let mut exchange =
        p21::parse(text.trim_start_matches('\u{feff}')).map_err(|error| error.to_string())?;
    sheets::normalize(&mut exchange)?;
    let structure = solidcore_record::step::product::read(&exchange)?;
    let styles = appearance::read(&exchange, &structure)?;
    if std::env::args().nth(1).as_deref() == Some("--appearance") {
        return write_styles(&mut io::stdout().lock(), &styles).map_err(|e| e.to_string());
    }
    let mut parts = assembly::read(&exchange, &structure)?;
    if std::env::args().nth(1).as_deref() == Some("--split-bodies") {
        let mut output_parts = Vec::new();
        for part in parts {
            if output_parts.len() + part.bodies.len() > MAX_PARTS {
                return Err("too many separate bodies".into());
            }
            if part.bodies.len() == 1 {
                output_parts.push(part);
                continue;
            }
            let mut labels: Vec<String> =
                serde_json::from_slice(&part.path).map_err(|e| e.to_string())?;
            if labels.len() >= 32 {
                return Err("body path too deep".into());
            }
            for body in part.bodies {
                let name = exchange
                    .get(body.entity)
                    .and_then(|entity| entity.params().first())
                    .and_then(solidcore_step::p21::Param::as_str)
                    .filter(|s| !s.trim().is_empty())
                    .unwrap_or("Unnamed body");
                // Keep duplicate names ambiguous on purpose. Rebinding will request an explicit ID.
                labels.push(name.to_owned());
                let path = serde_json::to_vec(&labels).map_err(|e| e.to_string())?;
                labels.pop();
                if path.len() > MAX_PATH {
                    return Err("body path too long".into());
                }
                output_parts.push(assembly::Part {
                    path,
                    scopes: part.scopes.clone(),
                    bodies: vec![body],
                });
            }
        }
        parts = output_parts;
    }
    let stdout = io::stdout();
    let mut output = BufWriter::with_capacity(64 * 1024, stdout.lock());
    output
        .write_all(b"MMS3")
        .map_err(|error| error.to_string())?;
    write_styles(&mut output, &styles).map_err(|e| e.to_string())?;
    write_count(&mut output, parts.len()).map_err(|error| error.to_string())?;

    // The host commits the stream only after a successful process exit. Keep one part in memory.
    for part in parts {
        let mut triangles = Vec::new();
        for body in part.bodies {
            append_mesh(&exchange, body, &mut triangles)
                .map_err(|error| format!("body #{}: {error}", body.entity))?;
        }
        if triangles.is_empty() {
            return Err("a part has no valid triangles".into());
        }
        write_part(&mut output, &part.path, &part.scopes, &triangles).map_err(|error| error.to_string())?;
    }
    output.flush().map_err(|error| error.to_string())
}

fn open_source() -> io::Result<File> {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        // Inspect the opened reparse point itself instead of following it.
        options.custom_flags(0x0020_0000);
    }
    let path = "pair.step";
    if !std::fs::symlink_metadata(path)?.is_file() {
        return Err(io::Error::other("pair.step must be a regular file"));
    }
    let file = options.open(path)?;
    let metadata = file.metadata()?;
    if !metadata.is_file() || metadata.len() > MAX_SOURCE {
        return Err(io::Error::other("invalid source file or size"));
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if metadata.file_attributes() & 0x400 != 0 {
            return Err(io::Error::other("pair.step must not be a reparse point"));
        }
    }
    Ok(file)
}

struct KernelTrims;

impl Trims for KernelTrims {
    fn trims(&self, face: &TrimFace<'_>) -> Fallible<Vec<Vec<Curve2>>> {
        let loops: Vec<Vec<EdgeUse<'_>>> = face
            .loops
            .iter()
            .map(|wire| {
                wire.iter()
                    .map(|usage| {
                        let edge = face
                            .edges
                            .get(usage.edge as usize)
                            .ok_or("invalid trim edge")?;
                        Ok(EdgeUse {
                            edge: usage.edge,
                            curve: edge.nurbs.unwrap_or(edge.curve),
                            interval: edge.interval,
                            forward: usage.forward,
                            tolerance: edge.tolerance,
                            given: usage.pcurve.as_ref(),
                        })
                    })
                    .collect::<Fallible<_>>()
            })
            .collect::<Fallible<_>>()?;
        pcurve::pcurves_within(
            face.nurbs.unwrap_or(face.surface),
            &loops,
            face.tolerance,
            Some(face.domain),
        )
        .map_err(|error| error.to_string())
    }
}

fn append_mesh(
    exchange: &p21::Exchange,
    body: assembly::Body,
    out: &mut Vec<Facet>,
) -> Fallible<()> {
    let context = body
        .context
        .map(|id| units::context(exchange, id))
        .unwrap_or_default();
    for item in topology::items(exchange, body.entity) {
        let solid = topology::read_solid_with(exchange, item, context, &KernelTrims)?;
        let size = diagonal(&solid.brep)?;
        let (plan, stats) =
            solidcore_tess::plan(&solid.brep, &MeshTolerance::export_of(size), size)
                .map_err(|error| error.to_string())?;
        if let Some(face) = stats.unmeshed.first() {
            return Err(format!(
                "face {} was not tessellated: {}",
                face.face, face.reason
            ));
        }
        let (mesh, refused) = plan.evaluate();
        if let Some(face) = refused.first() {
            return Err(format!(
                "face {} was not evaluated: {}",
                face.face, face.reason
            ));
        }
        if mesh.triangles.len() != mesh.tri_face.len() {
            return Err("mesh face ownership is incomplete".into());
        }
        let mut covered = vec![false; solid.brep.faces.len()];
        let flipped = determinant(&body.world) < 0.0;
        for (indices, &face) in mesh.triangles.iter().zip(&mesh.tri_face) {
            let points = mesh.tri(indices).ok_or("invalid triangle index")?;
            let mut placed = points.map(|point| apply(&body.world, [point.x, point.y, point.z]));
            if flipped {
                placed.swap(1, 2);
            }
            if !nondegenerate(&placed)? {
                continue;
            }
            *covered
                .get_mut(face as usize)
                .ok_or("invalid triangle face")? = true;
            if out.len() == MAX_TRIANGLES {
                return Err("a part exceeds 2000000 triangles".into());
            }
            out.push(Facet {
                points: placed,
                face: *solid
                    .face_origin
                    .get(face as usize)
                    .ok_or("missing source face")?,
                body: body.entity,
                definition: body.definition,
            });
        }
        if covered.is_empty() || covered.contains(&false) {
            return Err("a body has a face without valid triangles".into());
        }
    }
    Ok(())
}

fn diagonal(brep: &Brep) -> Fallible<f64> {
    let mut low = [f64::INFINITY; 3];
    let mut high = [f64::NEG_INFINITY; 3];
    for vertex in &brep.vertices {
        for (axis, coordinate) in vertex.point.into_iter().enumerate() {
            low[axis] = low[axis].min(coordinate);
            high[axis] = high[axis].max(coordinate);
        }
    }
    let [x, y, z] = difference(high, low);
    let size = x.hypot(y).hypot(z);
    if size.is_finite() {
        // A periodic body can have one vertex even when its faces are large.
        Ok(size.max(1.0))
    } else {
        Err("invalid body bounds".into())
    }
}

fn apply(matrix: &Matrix4, p: Point) -> Point {
    std::array::from_fn(|i| {
        p[0] * matrix[0][i] + p[1] * matrix[1][i] + p[2] * matrix[2][i] + matrix[3][i]
    })
}

fn determinant(matrix: &Matrix4) -> f64 {
    let a = [matrix[0][0], matrix[0][1], matrix[0][2]];
    let b = [matrix[1][0], matrix[1][1], matrix[1][2]];
    let c = [matrix[2][0], matrix[2][1], matrix[2][2]];
    let [x, y, z] = cross(b, c);
    a[0] * x + a[1] * y + a[2] * z
}

fn difference(a: Point, b: Point) -> Point {
    std::array::from_fn(|i| a[i] - b[i])
}

fn cross(a: Point, b: Point) -> Point {
    [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]
}

fn nondegenerate([a, b, c]: &Triangle) -> Fallible<bool> {
    let u = difference(*b, *a);
    let v = difference(*c, *a);
    if a.iter()
        .chain(&u)
        .chain(&v)
        .any(|coordinate| !coordinate.is_finite())
    {
        return Err("non-finite triangle coordinate or edge".into());
    }
    let size = |edge: Point| edge.into_iter().map(f64::abs).fold(0.0, f64::max);
    let (u_len, v_len) = (size(u), size(v));
    Ok(u_len > 0.0 && v_len > 0.0 && cross(u.map(|x| x / u_len), v.map(|x| x / v_len)) != [0.0; 3])
}

fn write_count(output: &mut impl Write, value: usize) -> io::Result<()> {
    output.write_all(&(value as u32).to_le_bytes())
}

fn write_styles(output: &mut impl Write, styles: &[u8]) -> io::Result<()> {
    write_count(output, styles.len())?;
    output.write_all(styles)
}

fn write_part(output: &mut impl Write, path: &[u8], scopes: &[u64], triangles: &[Facet]) -> io::Result<()> {
    write_count(output, path.len())?;
    output.write_all(path)?;
    write_count(output, scopes.len())?;
    for scope in scopes {
        output.write_all(&scope.to_le_bytes())?;
    }
    write_count(output, triangles.len())?;
    for triangle in triangles {
        output.write_all(&triangle.face.to_le_bytes())?;
        output.write_all(&triangle.body.to_le_bytes())?;
        output.write_all(&triangle.definition.to_le_bytes())?;
        let mut record = [0; 9 * size_of::<f64>()];
        for (coordinate, bytes) in triangle
            .points
            .iter()
            .flatten()
            .zip(record.chunks_exact_mut(8))
        {
            bytes.copy_from_slice(&coordinate.to_le_bytes());
        }
        output.write_all(&record)?;
    }
    Ok(())
}
