using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicPlan(XDocument Doc, string Name, string Group, string XmlType, string? XmlGroup,
    int Nodes, int Axes, Dictionary<string, KinematicImage> Bindings, Dictionary<string, double[]> Transforms)
{
    internal Dictionary<string, (string Path, string Hash)> OriginalHulls { get; init; } = new();
    internal object[] NonlinearDrives { get; init; } = [];
    internal bool RequiresExternalCoordination { get; init; }
}

public static partial class OsdTools
{
    internal static XDocument LoadDraftXml(byte[] bytes)
    {
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = LinksXmlLimit
        });
        return XDocument.Load(reader);
    }

    private static object[] DescribeDrives(KinematicTree tree,
        Dictionary<string, KinematicHarmonicApproximation> reports) =>
        tree.Nodes.Where(n => n.Drive?.Nonlinear == true).Select(n => new
        {
            nodeId = n.Id, n.Drive!.Source, n.Drive.OutputAddress,
            mode = reports.ContainsKey(n.Id) ? (n.Kind == "rotary" ? "rotaryApproximation" : "harmonicApproximation") :
                n.Drive.OutputAddress != null ? "externalCoordinates" :
                KinematicDriveExport.TryNativeAffine(n, tree.Nodes.First(a => a.Id == n.Drive.RootId), out double scale)
                    ? scale == 0 ? "fixed" : "nativeAffine" : "rotaryChain",
            approximation = reports.TryGetValue(n.Id, out var report) ? n.Kind == "rotary" ? (object)new
            {
                requestedToleranceDeg = n.Drive.XmlTolerance, maximumErrorDeg = report.MaximumError,
                rootId = n.Drive.RootId, report.Minimum, report.Maximum, joints = report.RotaryJoints.Length,
                errorScope = "mathematicalXmlOrientation"
            } : new
            {
                requestedToleranceMm = n.Drive.XmlTolerance, maximumErrorMm = report.MaximumError,
                rootId = n.Drive.RootId, report.Minimum, report.Maximum, harmonics = report.Harmonics.Length,
                errorScope = "mathematicalXmlChain"
            } : null,
            law = n.Drive.Law?.Definition, ratio = n.Drive.Law == null ? (double?)n.Drive.Ratio : null,
            offset = n.Drive.Law == null ? (double?)n.Drive.Offset : null
        }).ToArray();

    private static async Task<KinematicPlan> PrepareKinematics(JsonElement definition, string id, Guid guid,
        bool generateCh, CancellationToken token, bool editorReady = false, bool framesOnly = false)
    {
        if (definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("swiss", out _))
            return KinematicSwiss.Build(definition, id, guid);
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("template", out _))
        {
            var tree = KinematicTree.Parse(definition);
            var reports = new Dictionary<string, KinematicHarmonicApproximation>();
            var expanded = KinematicDriveExport.Expand(tree, reports);
            var generated = KinematicXml.Build(expanded, definition, id, guid, previewOnly: true);
            return new(generated, tree.Name, tree.Group, "AbstractMachine",
                KinematicXml.Group(tree), tree.Nodes.Length, tree.Nodes.Count(n => n.Address != null || n.Drive?.OutputAddress != null),
                tree.Nodes.Where(n => n.Image != null).ToDictionary(n => n.Id, n => n.Image!),
                KinematicDriveExport.ImageTransforms(tree, expanded))
            {
                RequiresExternalCoordination = tree.Nodes.Any(n => n.Drive?.OutputAddress != null),
                NonlinearDrives = DescribeDrives(tree, reports)
            };
        }
        var fields = KinematicTree.Fields(definition, "definition", "name", "template", "images", "axes", "collisionPairs", "hulls", "machineDimensions", "holders", "submachines", "toolChange", "edits", "properties", "floorCS", "assembly", "leads", "drawingDimensions", "visual", "latheConnectors", "equipmentSelections", "machineSettings");
        if (framesOnly)
        {
            if (fields["name"].ValueKind == JsonValueKind.Undefined)
                fields["name"] = JsonSerializer.SerializeToElement("Preview");
            fields["images"] = JsonSerializer.SerializeToElement(new { });
            fields["hulls"] = default;
        }
        var template = KinematicTree.Fields(fields["template"], "template", "path", "standard", "sha256", "expand", "baseSha256", "declarations");
        if (template["declarations"].ValueKind != JsonValueKind.Undefined)
        {
            if (template.Any(field => field.Key != "declarations" && field.Value.ValueKind != JsonValueKind.Undefined))
                throw new McpException("KINEMATIC_TEMPLATE_DECLARATIONS: declarations is an independent template source");
            var document = await KinematicStandard.ExpandDeclarations(template["declarations"], token);
            var machine = document.Root!.Element("SCType")!;
            if (fields["properties"].ValueKind != JsonValueKind.Undefined)
                KinematicStandardProperties.Apply(machine, fields["properties"], KinematicStandard.DeclarationProperties(machine));
            return PrepareTemplate(document, fields, definition, id, guid, generateCh, "", editorReady, framesOnly);
        }
        string hash = KinematicTree.ReadText(template["sha256"], "template.sha256");
        if (template["standard"].ValueKind != JsonValueKind.Undefined)
        {
            if (template["path"].ValueKind != JsonValueKind.Undefined || template["baseSha256"].ValueKind != JsonValueKind.Undefined || fields["hulls"].ValueKind != JsonValueKind.Undefined)
                throw new McpException("KINEMATIC_STANDARD_PROFILE: no template.path or original hulls with standard");
            string standard = KinematicTree.ReadText(template["standard"], "template.standard");
            string name = KinematicTree.ReadText(fields["name"], "name");
            bool expand = template["expand"].ValueKind != JsonValueKind.Undefined &&
                TemplateBool(template["expand"], "template.expand") == "True";
            if (expand)
            {
                if (KinematicStandard.IsMillingLayout(standard))
                    throw new McpException("KINEMATIC_STANDARD_EXPAND: milling layout is already explicit");
                return PrepareTemplate(KinematicStandard.Expand(standard, hash, name, id, guid, fields["properties"]),
                    fields, definition, id, guid, generateCh, "", editorReady, framesOnly);
            }
            var inherited = KinematicStandard.Build(standard, hash, name,
                id, guid, fields["axes"], fields["images"], fields["toolChange"], fields["properties"]);
            if (TemplateXmlType(inherited.Root!.Element("SCType")!) != "AbstractMachine")
            {
                if (editorReady || new[] { "machineDimensions", "holders", "submachines", "edits", "equipmentSelections" }
                    .Any(k => fields[k].ValueKind != JsonValueKind.Undefined))
                    throw new McpException("KINEMATIC_STANDARD_PROFILE: use template.expand for structural edits");
                fields["axes"] = default;
                fields["toolChange"] = default;
            }
            return PrepareTemplate(inherited, fields, definition, id, guid, generateCh, "", editorReady, framesOnly);
        }
        bool resolve = template["expand"].ValueKind != JsonValueKind.Undefined &&
            TemplateBool(template["expand"], "template.expand") == "True";
        if (!resolve && (template["baseSha256"].ValueKind != JsonValueKind.Undefined ||
            fields["properties"].ValueKind != JsonValueKind.Undefined))
            throw new McpException("KINEMATIC_STANDARD_PROFILE: local properties require template.expand");
        string path = KinematicTree.ReadText(template["path"], "template.path");
        var xml = await Snapshot(path, hash.ToLowerInvariant(), token, ".xml", limit: LinksXmlLimit);
        ParseLinks(xml, token, includeSchemaPaths: true);
        var local = LoadDraftXml(xml);
        if (resolve)
        {
            if (local.Root?.Elements("SCType").Where(n => n.Element("Schema") != null).ToArray() is not [var source])
                throw new McpException("KINEMATIC_INHERITED_LAYOUT");
            var baseHash = KinematicTree.ReadText(template["baseSha256"], "template.baseSha256");
            local = KinematicStandard.ExpandInherited(local, source, baseHash, fields["properties"]).Doc;
        }
        return PrepareTemplate(local, fields, definition, id, guid, generateCh,
            Path.GetDirectoryName(Path.GetFullPath(path))!, editorReady, framesOnly);
    }

    private static KinematicPlan PrepareTemplate(XDocument doc, Dictionary<string, JsonElement> fields,
        JsonElement definition, string id, Guid guid, bool generateCh, string folder, bool editorReady, bool framesOnly)
    {
        string name = KinematicTree.ReadText(fields["name"], "name");
        if (doc.Root is not { } root || root.Name != "SCCollection" ||
            root.Elements("SCType").Where(n => n.Element("Schema") != null).ToArray() is not [var machine] ||
            !bool.TryParse((string?)machine.Attribute("Enabled"), out bool enabled) || !enabled ||
            TemplateXmlType(machine) is not { } type ||
            type is not ("AbstractMachine" or "AbstractMillMachine" or "AbstractWireEDMMachine"
                or "AbstractArticulatedRobot" or "SwissLathe2ChannelTemplate") && !KinematicStandard.IsRobotLayout(type) ||
            machine.Elements("Schema").ToArray() is not [var schema] ||
            machine.Elements("MachineStateParameters").ToArray() is not [var state])
            throw new McpException("KINEMATIC_TEMPLATE_LAYOUT");
        // The editor's preview PNG is disposable. Remove its reference below without
        // opening it. Importing an attached CAD project would require a separate profile.
        if (editorReady && root.Descendants("SCType").Where(e => (string?)e.Attribute("ID") == "CADFiles")
                .Any(e => e.HasElements || !string.IsNullOrWhiteSpace(e.Value) ||
                    e.Attributes().Any(a => a.Name.LocalName is not ("ID" or "Type" or "Enabled") &&
                        !string.IsNullOrWhiteSpace(a.Value))))
            throw new McpException(KinematicTemplateEditor.Error);
        // A template edits the exported joints directly. Its former drive
        // recipe no longer describes the new machine and must not follow it.
        DriveSourceComments(doc).Remove();
        root.SetAttributeValue("ID", "");
        root.Elements("SCType").Where(e => (string?)e.Attribute("ID") == "SchemeContentHash").Remove();
        machine.SetAttributeValue("ID", id);
        machine.SetAttributeValue("Caption", name);
        if (editorReady) machine.SetAttributeValue("Enabled", "True");
        foreach (var (key, value) in new[] { ("GUID", guid.ToString("B")), ("Name", name) })
        {
            if (machine.Elements(key).ToArray() is not [var field]) throw new McpException("KINEMATIC_TEMPLATE_LAYOUT");
            field.SetAttributeValue("DefaultValue", value);
        }
        foreach (var meta in schema.Elements("SCType").Where(e => (string?)e.Attribute("ID") == "MechanismGuid"))
        {
            KinematicDrawing.Rebind(schema, (string?)meta.Attribute("DefaultValue"), guid.ToString("D"));
            meta.SetAttributeValue("DefaultValue", guid.ToString("D"));
        }
        machine.Elements().Where(e => KinematicCollisions.Id(e) == "MachineMakerVersion").Remove();
        machine.Elements("Image").Remove();
        root.Descendants("SCType").Where(e => (string?)e.Attribute("ID") == "CADFiles").Remove();
        var changes = new TemplateChanges(machine, schema, state, guid);
        changes.RestoreBranchRecipes();
        changes.RestoreValueBindings();
        if (fields["drawingDimensions"].ValueKind != JsonValueKind.Undefined)
            KinematicDrawing.Apply(schema, JsonSerializer.SerializeToElement(Array.Empty<int>()));
        changes.Apply(fields["edits"]);
        if (fields["equipmentSelections"].ValueKind != JsonValueKind.Undefined && type != "AbstractMachine")
            throw new McpException("KINEMATIC_STANDARD_PROFILE: expand before selecting equipment");
        KinematicEquipmentSelections.Apply(schema, fields["equipmentSelections"]);
        ApplyTemplateDimensions(machine, fields["machineDimensions"]);
        ApplyTemplateHolders(schema, fields["holders"]);
        ApplyAxes(machine, state, fields["axes"], type == "AbstractMachine");
        changes.UpdateValueBindings();
        changes.MaterializeLinkedBranches();
        ApplyTemplateSubmachines(machine, schema, fields["submachines"]);
        var (bindings, hulls) = framesOnly
            ? (new Dictionary<string, KinematicImage>(), new Dictionary<string, (string Path, string Hash)>())
            : BindTemplateGeometry(root, schema, fields, type, folder, generateCh, changes);
        KinematicSettings.ToolChange(machine, fields["toolChange"]);
        KinematicCollisions.Apply(machine, definition);
        KinematicLatheConnectors.Apply(machine, fields["latheConnectors"]);
        KinematicDrawing.Apply(schema, fields["drawingDimensions"]);
        KinematicVisual.Apply(machine, fields["visual"]);
        KinematicLeads.Apply(machine, fields["leads"]);
        changes.Validate(definition);
        if (type == "AbstractMachine" && (framesOnly || fields["edits"].ValueKind != JsonValueKind.Undefined))
            KinematicClones.ValidateMotionLinks(schema);
        KinematicFloor.Apply(machine, fields["floorCS"]);
        KinematicAssembly.Apply(machine, fields["assembly"]);
        KinematicMachineSettings.Apply(machine, fields["machineSettings"]);
        if (changes.BakedFrames.Count != 0)
        {
            if (!framesOnly && changes.BakedFrames.Keys.Any(key =>
                !bindings.TryGetValue(key, out var image) || image.AllowEmptyAxis || hulls.ContainsKey(key)))
                throw new McpException("KINEMATIC_TEMPLATE_CLONE: bakeFrame requires nonempty OSD and no reused CH");
            foreach (var a in machine.Descendants().Attributes())
            {
                if (a.Name.LocalName is "ID" or "Caption" or "Type" or "IsClonedByNode") continue;
                if (a.Value.Split(['/', '\\', '.', ',', '[', ']'], StringSplitOptions.RemoveEmptyEntries)
                    .Any(changes.BakedFrames.ContainsKey) && a.Parent?.Name != "ImageFile")
                    throw new McpException("KINEMATIC_TEMPLATE_CLONE: a baked frame is referenced outside the image set");
            }
        }
        foreach (var (key, matrix) in changes.MountedFrames) changes.BakedFrames.Add(key, matrix);
        string? group = (string?)machine.Element("Group")?.Attribute("DefaultValue");
        string fallbackGroup = type switch
        {
            "SwissLathe2ChannelTemplate" => "Swiss",
            "AbstractMillMachine" => "Milling",
            "AbstractWireEDMMachine" => "WireEDM",
            "AbstractArticulatedRobot" => "Robot",
            _ when KinematicStandard.IsRobotLayout(type) => "Robot",
            _ => "Inherited"
        };
        changes.StoreBranchRecipes();
        if (editorReady) KinematicTemplateEditor.Validate(doc, id);
        return new(doc, name, type == "SwissLathe2ChannelTemplate" ? fallbackGroup : group ?? fallbackGroup, type, group,
            schema.DescendantsAndSelf().Count(e => e == schema || e.Element("ImageFile") != null ||
                IsBranchElement(e)),
            state.Elements().Count(e => e.HasElements), bindings, changes.BakedFrames)
        {
            OriginalHulls = hulls, NonlinearDrives = changes.Drives.ToArray(),
            RequiresExternalCoordination = changes.ExternalCoordination
        };
    }

    private static (Dictionary<string, KinematicImage>, Dictionary<string, (string Path, string Hash)>)
        BindTemplateGeometry(XElement root, XElement schema, Dictionary<string, JsonElement> fields,
            string type, string folder, bool generateCh, TemplateChanges changes)
    {
        // Never follow paths in a template. Only the caller's pinned local bindings are opened.
        if (fields["images"].ValueKind != JsonValueKind.Object) throw new McpException("KINEMATIC_TEMPLATE_IMAGES");
        var bindings = new Dictionary<string, KinematicImage>(StringComparer.Ordinal);
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in fields["images"].EnumerateObject())
        {
            if (item.Name != "Schema") KinematicTree.CheckId(item.Name, "images");
            var image = KinematicTree.ParseImage(item.Value, "images." + item.Name);
            if (image.Frame != "local" || !available.Add(item.Name))
                throw new McpException("KINEMATIC_TEMPLATE_IMAGE: " + item.Name);
            bindings.Add(item.Name, image);
        }
        if (type == "AbstractMachine" && (folder.Length == 0 || fields["template"].TryGetProperty("baseSha256", out _)))
            KinematicStandard.BindMillingImages(schema, fields["images"]);
        foreach (var (key, image) in changes.MountedImages)
            if (!available.Add(key) || !bindings.TryAdd(key, image))
                throw new McpException("KINEMATIC_TEMPLATE_IMAGE: duplicate mounted binding " + key);
        var reusedImages = changes.ReusedImages;
        if (reusedImages.Count > 0)
        {
            var targets = schema.Descendants("ImageFile").Where(e => reusedImages.ContainsKey(KinematicCollisions.Id(e.Parent!)))
                .ToDictionary(e => KinematicCollisions.Id(e.Parent!), StringComparer.Ordinal);
            foreach (var (target, donor) in reusedImages)
            {
                if (!targets.TryGetValue(target, out var link)) continue;
                if (!bindings.TryGetValue(donor, out var image))
                    throw new McpException("KINEMATIC_TEMPLATE_CLONE: reuseImages requires only the original binding for " + donor);
                if (bindings.TryGetValue(target, out var previous))
                {
                    if (!changes.RestoredBranchImages.TryGetValue(target, out string? ch))
                        throw new McpException("KINEMATIC_TEMPLATE_CLONE: unexpected clone image binding for " + target);
                    if (previous.Sha256 == image.Sha256)
                    {
                        if (!generateCh && fields["hulls"].ValueKind == JsonValueKind.Object &&
                            fields["hulls"].TryGetProperty(target, out _))
                            link.SetAttributeValue("CHFileName", ch);
                        continue;
                    }
                    bindings[target] = image;
                }
                else if (!bindings.TryAdd(target, image) || !available.Add(target))
                    throw new McpException("KINEMATIC_TEMPLATE_CLONE: duplicate clone image binding for " + target);
            }
        }
        KinematicClones.BindLinked(schema, bindings, available);
        var hulls = new Dictionary<string, (string Path, string Hash)>(StringComparer.Ordinal);
        if (fields["hulls"].ValueKind != JsonValueKind.Undefined)
        {
            if (generateCh || fields["hulls"].ValueKind != JsonValueKind.Object)
                throw new McpException("KINEMATIC_TEMPLATE_HULLS");
            foreach (var item in fields["hulls"].EnumerateObject())
            {
                var pin = KinematicTree.Fields(item.Value, "hulls." + item.Name, "path", "sha256");
                if (changes.MountedImages.ContainsKey(item.Name) || !bindings.ContainsKey(item.Name) || !hulls.TryAdd(item.Name,
                    (KinematicTree.ReadText(pin["path"], "hulls.path"),
                     KinematicTree.ReadText(pin["sha256"], "hulls.sha256").ToLowerInvariant())))
                    throw new McpException("KINEMATIC_TEMPLATE_HULL: " + item.Name);
            }
        }
        foreach (var link in root.Descendants("ImageFile"))
        {
            string key = KinematicCollisions.Id(link.Parent!);
            if (!bindings.ContainsKey(key) && !link.HasElements && string.IsNullOrWhiteSpace(link.Value) &&
                (string?)link.Attribute("DefaultValue") == "" && link.Attribute("CHFileName") == null)
                continue; // An explicit empty override suppresses an inherited image.
            if (link.HasElements || !string.IsNullOrWhiteSpace(link.Value) ||
                !bindings.ContainsKey(key) || !available.Remove(key))
                throw new McpException("KINEMATIC_TEMPLATE_BINDING: " + key);
            if (hulls.TryGetValue(key, out var hull))
            {
                // Allow reuse only for the exact local OSD/CH siblings named by the source.
                bool Original(string attribute, string path) =>
                    (string?)link.Attribute(attribute) is { Length: > 0 } reference &&
                    RelativeModel(reference, Path.GetExtension(path)) is { } relative &&
                    !Path.IsPathRooted(relative) &&
                    string.Equals(Path.GetFullPath(relative, folder), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
                if (!Original("DefaultValue", bindings[key].Path) || !Original("CHFileName", hull.Path) ||
                    !string.Equals(Path.ChangeExtension(bindings[key].Path, ".ch"), hull.Path, StringComparison.OrdinalIgnoreCase))
                    throw new McpException("KINEMATIC_TEMPLATE_HULL_MISMATCH: " + key);
            }
            else if (!generateCh && !string.IsNullOrWhiteSpace((string?)link.Attribute("CHFileName")))
                throw new McpException("KINEMATIC_TEMPLATE_REQUIRES_CH");
            else if (generateCh && (string?)link.Attribute("CHFileName") is { Length: > 0 } previousHull &&
                RelativeModel(previousHull, ".ch") == null)
                throw new McpException("KINEMATIC_EDITOR_IMAGE_LINK");
            link.SetAttributeValue("CHFileName", null);
            link.SetAttributeValue("DefaultValue", $@"Images\{key}.osd");
        }
        if (available.Count != 0) throw new McpException("KINEMATIC_TEMPLATE_UNUSED_IMAGE: " + available.First());
        return (bindings, hulls);
    }

    private static void ApplyAxes(XElement machine, XElement state, JsonElement overrides, bool canRename)
    {
        if (overrides.ValueKind == JsonValueKind.Undefined) return;
        if (overrides.ValueKind != JsonValueKind.Array) throw new McpException("KINEMATIC_TEMPLATE_AXES");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in overrides.EnumerateArray())
        {
            var f = KinematicTree.Fields(input, "axes", "id", "min", "max", "home", "design", "control", "increment", "hasBrake", "address", "priority", "order");
            string id = KinematicTree.ReadText(f["id"], "axes.id");
            if (!seen.Add(id) || state.Elements().Where(e => KinematicCollisions.Id(e) == id).ToArray()
                is not [var axis] || !IsTemplateAxis(axis))
                throw new McpException("KINEMATIC_TEMPLATE_AXIS: " + id);
            double? Update(string key, string property)
            {
                var matching = axis.Elements().Where(e => KinematicCollisions.Id(e) == property).ToArray();
                if (matching.Length > 1) throw new McpException("KINEMATIC_TEMPLATE_AXIS: " + id);
                var field = matching.SingleOrDefault();
                if (f[key].ValueKind == JsonValueKind.Undefined)
                {
                    if (field == null) return null;
                    if (!double.TryParse((string?)field.Attribute("DefaultValue"), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var old) || !double.IsFinite(old))
                        throw new McpException("KINEMATIC_TEMPLATE_AXIS_VALUE: " + id);
                    return old;
                }
                if (f[key].ValueKind != JsonValueKind.Number || !f[key].TryGetDouble(out var value) ||
                    !float.IsFinite((float)value)) throw new McpException("KINEMATIC_TEMPLATE_AXIS_VALUE: " + id);
                if (field == null)
                    axis.Add(new XElement(property, new XAttribute("DefaultValue", value)));
                else
                    SetTemplateLiteral(field, value);
                return value;
            }
            ApplyTemplateAxisSettings(machine, state, axis, f, canRename);
            if (f["design"].ValueKind != JsonValueKind.Undefined) Update("design", "DesignTimeValue");
            if (f["min"].ValueKind != JsonValueKind.Undefined || f["max"].ValueKind != JsonValueKind.Undefined ||
                f["home"].ValueKind != JsonValueKind.Undefined)
            {
                var min = Update("min", "Min");
                var max = Update("max", "Max");
                var home = Update("home", "InitialValue");
                if (min > max || home < min || home > max)
                    throw new McpException("KINEMATIC_TEMPLATE_LIMITS: " + id);
            }
        }
    }
}
