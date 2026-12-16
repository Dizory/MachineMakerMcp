using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal static bool IsBranchElement(XElement e) => TemplateXmlType(e) is
        "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" or
        "TMachineAxis" or "TMachineNode" or "TToolHolderNode" or "TWorkpieceHolderNode" or
        "TMillToolHolder" or "TLatheCutterHolder" or "TCutter6DToolHolder" or "TMachineEquipmentBaseNode" or "TCaseNode";

    private static XElement? BranchAtPath(XElement schema, string path)
    {
        var ids = path.Split('/');
        if (ids.Length < 2 || ids[0] != "Schema") return null;
        XElement current = schema;
        foreach (var id in ids.Skip(1))
        {
            if (current.Elements().Where(e => IsBranchElement(e) && KinematicCollisions.Id(e) == id)
                .ToArray() is not [var child]) return null;
            current = child;
        }
        return current;
    }

    private sealed partial class TemplateChanges(XElement machine, XElement schema, XElement state, Guid guid)
    {
        private static string Id(XElement e) => KinematicCollisions.Id(e);
        private static string? Value(XElement e) => (string?)e.Attribute("DefaultValue");
        private static McpException Error(string reason) => new("KINEMATIC_TEMPLATE_EDIT: " + reason);
        private readonly HashSet<string> removed = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> removedAddresses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> affectedParents = new(StringComparer.OrdinalIgnoreCase);
        // A report describes the law and range used to generate the XML. Never
        // return that report for a chain subsequently changed by another edit.
        private readonly HashSet<XElement> driveNodes = [];
        private readonly Dictionary<XElement, XElement> driveParameters = [];
        internal List<object> Drives { get; } = [];
        internal Dictionary<string, double[]> BakedFrames { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, KinematicImage> MountedImages { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, double[]> MountedFrames { get; } = new(StringComparer.Ordinal);
        private bool mounted;
        private readonly Dictionary<XElement, Dictionary<string, JsonElement>> linkedBranches = new();

        internal void MaterializeLinkedBranches()
        {
            foreach (var (source, fields) in linkedBranches)
            {
                if (!source.Ancestors().Contains(schema) ||
                    source.Ancestors().Any(linkedBranches.ContainsKey) ||
                    source.DescendantsAndSelf().Any(driveNodes.Contains))
                    throw Error("linkedBranchCopies requires a surviving, nonoverlapping ordinary branch");
                foreach (var parent in source.Ancestors().TakeWhile(n => n != machine))
                    affectedParents.Add(Id(parent));
                var oldState = state.Elements().ToHashSet();
                KinematicClones.Apply(schema, source, fields, removed, state, removedAddresses, ReusedImages);
                var edit = JsonSerializer.SerializeToElement(fields.Where(pair => pair.Value.ValueKind != JsonValueKind.Undefined)
                    .ToDictionary(pair => pair.Key, pair => pair.Value));
                exportedBranches.Add((source, edit, source.ElementsAfterSelf().Take(fields["count"].GetInt32()).ToArray(),
                    state.Elements().Where(node => !oldState.Contains(node)).ToArray()));
            }
        }
        internal Dictionary<string, string> ReusedImages { get; } = new(StringComparer.Ordinal);
        internal bool ExternalCoordination { get; private set; }

        private XElement Node(string id)
        {
            if (id == "Schema") return schema;
            var node = id.Contains('/') ? BranchAtPath(schema, id) :
                schema.Descendants().Where(n => IsBranchElement(n) && Id(n) == id).ToArray() is [var match] ? match : null;
            if (node == null || node.Attribute("IsFloor") != null || node.Attribute("IsClonedByNode") != null ||
                KinematicLatheConnectors.IsNativeConnector(node)) throw Error("missing, ambiguous or protected node " + id);
            return node;
        }

        private XElement Parent(string id)
        {
            XElement p = Node(id);
            if (p != schema && TemplateXmlType(p) is not ("TMachineAxis" or "TMachineNode" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ"))
                throw Error("expected a frame or axis parent " + id);
            foreach (var e in p.AncestorsAndSelf().TakeWhile(n => n != machine)) affectedParents.Add(Id(e));
            return p;
        }

        // Generic XML puts the workpiece frame on a single-purpose parent.
        private static XElement WithFrame(XElement node) =>
            TemplateXmlType(node) == "TWorkpieceHolderNode" && node.Parent is { } p &&
            TemplateXmlType(p) == "TMachineNode" && Id(p) == Id(node) + "WorkpieceWrapper" &&
            p.Elements().All(e => e == node || e.Name == "Matrix") ? p : node;

        internal void Apply(JsonElement edits)
        {
            if (edits.ValueKind == JsonValueKind.Undefined) return;
            if (edits.ValueKind != JsonValueKind.Array || edits.GetArrayLength() > 512)
                throw Error("expected up to 512 edits");
            foreach (var edit in edits.EnumerateArray())
            {
                if (BakedFrames.Count > 0) throw Error("linkedCopies with bakeFrame must be the final edit");
                if (edit.ValueKind != JsonValueKind.Object || !edit.TryGetProperty("op", out var action))
                    throw Error("op required");
                string op = KinematicTree.ReadText(action, "edits.op");
                if (mounted && op != "mount") throw Error("place mount operations last in edits");
                string[] keys = op switch
                {
                    "mount" => ["op", "parent", "branch"],
                    "add" => ["op", "parent", "nodes", "group"],
                    "move" => ["op", "id", "parent"],
                    "axis" => ["op", "id", "channel", "direction", "scale", "rapidFeed"],
                    "remove" => ["op", "id", "subtree"],
                    "frame" => ["op", "id", "origin", "rotation"],
                    "dimensionLink" => ["op", "id", "coordinate", "dimension"],
                    "bindRail" => ["op", "id", "parameter"],
                    "visualRotation" => ["op", "id", "rotation"],
                    "caption" => ["op", "id", "value"],
                    "value" or "bindValue" => ["op", "path", "value"],
                    "image" => ["op", "id", "enabled"],
                    "visibility" => ["op", "id", "holder"],
                    "clone" => ["op", "id", "count", "center", "axes", "reuseImages"],
                    "linkedBranchCopies" => ["op", "id", "count", "center", "axes"],
                    "linkedCopies" => ["op", "id", "count", "bakeFrame"],
                    _ => throw Error("unknown op " + op)
                };
                var f = KinematicTree.Fields(edit, "edits." + op, keys);
                string Text(string key) => KinematicTree.ReadText(f[key], "edits." + op + "." + key);
                if (op == "bindValue")
                {
                    BindValue(Text("path"), f["value"]);
                    continue;
                }
                if (op == "value")
                {
                    string path = Text("path");
                    XElement target = machine;
                    foreach (var part in path.Split('/')) target = TemplateChild(target, part);
                    if (target.AncestorsAndSelf().FirstOrDefault(IsBranchElement) is { } owner && driveNodes.Contains(owner))
                        throw Error("set the drive geometry in edits.add.nodes");
                    string? kind = TemplateScalarKind(target);
                    object value = f["value"].ValueKind == JsonValueKind.Object && kind is ("number" or "integer")
                        ? EvaluateFormula(path, kind, f["value"])
                        : kind switch
                    {
                        "integer" => TemplateInt(f["value"], path, int.MinValue),
                        "boolean" => TemplateBool(f["value"], path),
                        "number" => TemplateNumber(f["value"], path),
                        _ => throw Error("expected an editable literal at " + path)
                    };
                    SetTemplateLiteral(target, value);
                    continue;
                }
                if (op == "caption")
                {
                    var item = Node(Text("id"));
                    if (item == schema) throw Error("use definition.name for the machine caption");
                    KinematicDrawing.RenameNode(schema, item, Text("value"));
                    item.SetAttributeValue("Caption", Text("value"));
                    continue;
                }
                if (TemplateXmlType(machine) != "AbstractMachine")
                    throw Error("structural edits require an explicit AbstractMachine tree");
                if (op == "mount")
                {
                    Mount(Parent(Text("parent")), f["branch"]);
                    mounted = true;
                    continue;
                }
                if (op == "add")
                {
                    var parent = Parent(Text("parent"));
                    string group = KinematicTree.ReadText(f["group"], "edits.add.group",
                        Value(machine.Element("Group") ?? machine) == "LatheMilling" ? "MillTurn" : "Milling");
                    Add(parent, f["nodes"], group);
                    continue;
                }

                var node = Node(Text("id"));
                if (op == "bindRail")
                {
                    BindRobotRail(machine, state, node, Text("parameter"));
                    continue;
                }
                if (op == "visualRotation")
                {
                    ApplyRobotVisualRotation(machine, node, f["rotation"]);
                    continue;
                }
                if (op == "visibility")
                {
                    if (node != schema && TemplateXmlType(node) is not ("TMachineNode" or "TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ"))
                        throw Error("visibility requires a base, frame or axis");
                    var holder = f["holder"].ValueKind == JsonValueKind.Null ? null : Node(Text("holder"));
                    if (holder != null && !KinematicApplications.IsHolder(holder)) throw Error("expected a tool holder");
                    KinematicApplications.Link(node, holder == null ? null : Id(holder));
                    continue;
                }
                if (op == "image")
                {
                    if (node != schema && TemplateXmlType(node) is not ("TMachineNode" or "TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ"))
                        throw Error("an image requires a base, frame or axis");
                    var links = node.Elements("ImageFile").ToArray();
                    if (links.Length > 1) throw Error("ambiguous ImageFile");
                    if (TemplateBool(f["enabled"], "edits.image.enabled") == "True")
                    {
                        if (links.Length == 0) node.Add(KinematicSettings.Value("ImageFile", "Images\\" + Id(node) + ".osd"));
                        else if (Value(links[0]) == "") links[0].SetAttributeValue("DefaultValue", "Images\\" + Id(node) + ".osd");
                    }
                    else links.Remove();
                    continue;
                }
                if (node == schema || TemplateXmlType(node) == "TMachineEquipmentBaseNode")
                    throw Error("protected node " + Id(node));
                var branch = WithFrame(node);
                if (driveNodes.Contains(branch) || (op is "remove" or "clone") && branch.Descendants().Any(driveNodes.Contains))
                    throw Error("set the drive geometry in edits.add.nodes");
                if (op == "linkedBranchCopies")
                {
                    if (!linkedBranches.TryAdd(branch, f))
                        throw Error("duplicate linkedBranchCopies donor " + Id(branch));
                    continue;
                }
                if (op is "clone" or "linkedCopies")
                {
                    if (branch.Parent == null || branch.Parent != schema && !IsBranchElement(branch.Parent))
                        throw Error("missing clone parent");
                    foreach (var e in branch.Ancestors().TakeWhile(n => n != machine)) affectedParents.Add(Id(e));
                    if (op == "linkedCopies")
                    {
                        var delta = f["bakeFrame"].ValueKind != JsonValueKind.Undefined &&
                            TemplateBool(f["bakeFrame"], "edits.linkedCopies.bakeFrame") == "True"
                            ? KinematicClones.DetachImageFrame(branch, f["count"]) : null;
                        KinematicClones.Linked(schema, branch, f["count"], removed, state);
                        if (delta != null)
                        {
                            BakedFrames.Add(Id(branch), delta);
                            foreach (var copy in branch.ElementsAfterSelf().Take(f["count"].GetInt32()))
                                BakedFrames.Add(Id(copy), delta);
                        }
                    }
                    else
                    {
                        bool reuse = f["reuseImages"].ValueKind != JsonValueKind.Undefined &&
                            TemplateBool(f["reuseImages"], "edits.clone.reuseImages") == "True";
                        KinematicClones.Apply(schema, branch, f, removed, state, removedAddresses, reuse ? ReusedImages : null);
                    }
                    continue;
                }
                if (op == "axis")
                {
                    var copies = node.ElementsAfterSelf().Where(e => (string?)e.Attribute("IsClonedByNode") == Id(node)).ToArray();
                    foreach (var copy in copies)
                        if (KinematicClones.Donor(copy) != node) throw Error("ambiguous linked axis " + Id(node));
                    EditAxis(node, f);
                    foreach (var copy in copies) EditAxis(copy, f);
                }
                else if (op == "move")
                {
                    var dest = Parent(Text("parent"));
                    if (dest.AncestorsAndSelf().Contains(branch)) throw Error("cycle at " + Id(branch));
                    if (dest.Elements().Any(e => e != branch && Id(e).Equals(Id(branch), StringComparison.OrdinalIgnoreCase)))
                        throw Error("ambiguous destination for " + Id(branch));
                    branch.Remove();
                    dest.Add(branch);
                }
                else if (op == "frame")
                {
                    if (TemplateXmlType(branch) == "TWorkpieceHolderNode")
                        throw Error("edit the workpiece parent frame");
                    var frame = Frame(f["origin"], f["rotation"]);
                    if (branch.Elements("Matrix").ToArray() is [var prior])
                    {
                        if (frame.HasElements) prior.ReplaceWith(frame);
                        else prior.Remove();
                    }
                    else if (branch.Element("Matrix") != null) throw Error("ambiguous Matrix");
                    else if (frame.HasElements) branch.AddFirst(frame);
                }
                else if (op == "dimensionLink")
                {
                    if (TemplateXmlType(branch) is not ("TMachineNode" or "TMachineAxis" or
                        "TToolAxisX" or "TToolAxisY" or "TToolAxisZ"))
                        throw Error("dimensionLink requires a frame or axis");
                    LinkDimension(branch, Text("coordinate"), Text("dimension"));
                }
                else
                {
                    bool subtree = f["subtree"].ValueKind != JsonValueKind.Undefined &&
                        TemplateBool(f["subtree"], "edits.remove.subtree") == "True";
                    if (!subtree && branch.Descendants().Any(n => IsBranchElement(n) && n != node))
                        throw Error("removing children requires subtree=true");
                    foreach (var target in branch.DescendantsAndSelf().Where(IsBranchElement))
                        KinematicDrawing.RenameNode(schema, target, null);
                    Remove(branch);
                }
            }
        }

        private string EvaluateFormula(string path, string kind, JsonElement value)
        {
            var formula = ParseTemplateFormula(path, kind, value);
            if (formula.UpdatedReferences.Any())
                throw Error("template formulas evaluate in edit order. Use [path] for the current value");
            return formula.Format((reference, _) => ReadFormulaNumber(FormulaField(reference)));
        }

        private void LinkDimension(XElement branch, string coordinate, string dimension)
        {
            if (coordinate is not ("X" or "Y" or "Z"))
                throw Error("dimensionLink coordinate must be X, Y or Z");
            var matrix = TemplateChild(branch, "Matrix");
            if (matrix.Attribute("DefaultValue") != null || matrix.Attribute("DefaultValueExpression") != null ||
                matrix.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)) ||
                matrix.Elements().Any(e => TemplateXmlType(e) is not ("TTranslateX" or "TTranslateY" or
                    "TTranslateZ" or "TRotateX" or "TRotateY" or "TRotateZ")) ||
                matrix.Elements().Where(e => TemplateXmlType(e) == "TTranslate" + coordinate)
                    .Take(2).ToArray() is not [var field] ||
                field.HasElements || !string.IsNullOrWhiteSpace(field.Value) ||
                field.Attribute("DefaultValueExpression") != null || Value(field) is not { } old ||
                (TemplateScalarKind(field) != "number" && !KinematicDimensions.TryReadMatrixLink(machine, old, out _)))
                throw Error("dimensionLink requires a unique existing Matrix translation on " + Id(branch));

            field.SetAttributeValue("DefaultValue", KinematicDimensions.MatrixLink(machine, dimension));
        }

        private static void EditAxis(XElement node, Dictionary<string, JsonElement> f)
        {
            if (TemplateXmlType(node) is not ("TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ") ||
                Value(TemplateChild(node, "AxisType")) is not ("Linear" or "Rotary"))
                throw Error("not a motion axis " + Id(node));
            void Set(string key, object value)
            {
                if (node.Elements().Any(e => Id(e) == key)) SetTemplateLiteral(TemplateChild(node, key), value);
                else node.Add(KinematicSettings.Value(key, value));
            }
            UpdateTemplateInt(node, f["channel"], "Channel", 0, allowNew: true);
            if (f["rapidFeed"].ValueKind != JsonValueKind.Undefined)
            {
                double rapid = TemplateNumber(f["rapidFeed"], "rapidFeed");
                if ((float)rapid <= 0) throw Error("positive rapidFeed required");
                Set("RapidFeed", rapid);
            }
            if (f["scale"].ValueKind != JsonValueKind.Undefined)
            {
                double scale = TemplateNumber(f["scale"], "scale");
                if ((float)scale == 0) throw Error("scale cannot be zero");
                Set("Scale", scale);
            }
            if (f["direction"].ValueKind == JsonValueKind.Undefined) return;
            if (Value(TemplateChild(node, "AxisType")) != "Linear")
                throw Error("rotate the frame of a rotary axis instead");
            var input = KinematicSettings.Point("Direction", f["direction"]);
            double[] v = input.Elements().Select(c => (double)c.Attribute("DefaultValue")!).ToArray();
            double length = double.Hypot(double.Hypot(v[0], v[1]), v[2]);
            if (length == 0) throw Error("direction cannot be zero");
            if (node.Element("Direction") == null) node.Add(input);
            var direction = TemplateChild(node, "Direction");
            for (int i = 0; i < 3; i++)
            {
                string key = "XYZ"[i].ToString();
                if (direction.Element(key) == null) direction.Add(KinematicSettings.Value(key, v[i] / length));
                else SetTemplateLiteral(TemplateChild(direction, key), v[i] / length);
            }
        }

        private static XElement Frame(JsonElement origin, JsonElement rotation)
        {
            var matrix = new XElement("Matrix");
            int index = 0;
            void Append(JsonElement vector, string type)
            {
                if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() != 3)
                    throw Error("frame requires origin and rotation triples");
                for (int i = 0; i < 3; i++)
                {
                    double v = TemplateNumber(vector[i], type);
                    if (v == 0) continue;
                    matrix.Add(new XElement("SCType", new XAttribute("ID", "T" + ++index),
                        new XAttribute("Type", type + "XYZ"[i]), new XAttribute("DefaultValue", v)));
                }
            }
            Append(rotation, "TRotate");
            Append(origin, "TTranslate");
            return matrix;
        }

        private void Add(XElement parent, JsonElement nodes, string group)
        {
            if (nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() is < 1 or > 512)
                throw Error("add expects an array of 1 to 512 branch nodes");
            var branchNodes = new List<object> { new { id = "Base", kind = "base" } };
            foreach (var n in nodes.EnumerateArray()) branchNodes.Add(n);
            var definition = JsonSerializer.SerializeToElement(new { name = "Branch", group, nodes = branchNodes });
            var tree = KinematicTree.Parse(definition);
            if (tree.Nodes.Any(n => n.Image != null)) throw Error("bind files with edits.image and images");
            Insert(parent, tree, definition, false);
        }

        private void Mount(XElement parent, JsonElement definition)
        {
            // Machine-wide settings belong to the receiving machine. Reject them here
            // instead of silently dropping a selector, a reference or a collision rule.
            KinematicTree.Fields(definition, "edits.mount.branch", "name", "group", "nodes", "equipment");
            var tree = KinematicTree.Parse(definition);
            if (tree.Nodes.Length is < 2 or > 513) throw Error("mount requires Base and 1 to 512 branch nodes");
            var root = definition.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "Base");
            KinematicTree.Fields(root, "edits.mount.Base", "id", "kind", "parent");
            Insert(parent, tree, definition, true);
        }

        private void Insert(XElement parent, KinematicTree tree, JsonElement definition, bool mount)
        {
            var reports = new Dictionary<string, KinematicHarmonicApproximation>();
            var expanded = KinematicDriveExport.Expand(tree, reports);
            var root = KinematicXml.Build(expanded, definition, "Branch", guid, previewOnly: true)
                .Root!.Element("SCType")!;
            var laws = DescribeDrives(tree, reports);
            Drives.AddRange(laws);
            ExternalCoordination |= tree.Nodes.Any(n => n.Drive?.OutputAddress != null);
            var branch = root.Element("Schema")!;
            var ids = schema.Descendants().Where(IsBranchElement).Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var e in branch.Descendants().Where(IsBranchElement))
                if (!ids.Add(Id(e)) || removed.Contains(Id(e))) throw Error("duplicate or retired node " + Id(e));
            if (mount)
            {
                foreach (var node in tree.Nodes)
                    if (node.Image != null) MountedImages.Add(node.Id, node.Image);
                foreach (var (key, matrix) in KinematicDriveExport.ImageTransforms(tree, expanded))
                    MountedFrames.Add(key, matrix);
            }
            var parameters = state.Elements().Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var addresses = state.Elements().SelectMany(e => e.Elements("Address")).Select(Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var axis in root.Element("MachineStateParameters")!.Elements())
            {
                string address = Value(axis.Element("Address")!)!;
                if (!parameters.Add(Id(axis)) || removed.Contains(Id(axis)) ||
                    !addresses.Add(address) || removedAddresses.Contains(address))
                    throw Error("duplicate or retired axis " + Id(axis));
                var parameter = new XElement(axis);
                state.Add(parameter);
                if (laws.Length != 0) driveParameters.Add(parameter, axis);
            }
            foreach (var e in branch.Elements().Where(IsBranchElement))
            {
                var copy = new XElement(e);
                foreach (var link in copy.Descendants("ToolAxisID").Where(x => Value(x) == "Schema"))
                    link.SetAttributeValue("DefaultValue", Id(parent));
                parent.Add(copy);
                if (laws.Length != 0) driveNodes.UnionWith(copy.DescendantsAndSelf().Where(IsBranchElement));
            }
        }

        private void Remove(XElement branch)
        {
            foreach (var item in branch.DescendantsAndSelf().Where(IsBranchElement)) removed.Add(Id(item));
            branch.Remove();
            var retained = schema.Descendants("ParameterName").Select(Value).ToHashSet(StringComparer.Ordinal);
            foreach (string? parameter in branch.Descendants("ParameterName").Select(Value).Distinct())
            {
                if (string.IsNullOrEmpty(parameter) || retained.Contains(parameter)) continue;
                var axis = TemplateChild(state, parameter);
                if (Value(TemplateChild(axis, "Address")) is { Length: > 0 } address) removedAddresses.Add(address);
                removed.Add(parameter);
                axis.Remove();
            }
        }

        internal void Validate(JsonElement definition)
        {
            if (TemplateXmlType(machine) == "AbstractMachine") KinematicApplications.ValidateLinks(schema);
            foreach (var (axis, original) in driveParameters)
                if (axis.Parent != state || !XNode.DeepEquals(axis, original))
                    throw Error("set the drive parameters in edits.add.nodes");
            if (affectedParents.Count != 0 && !definition.TryGetProperty("collisionPairs", out _))
                foreach (var side in machine.Elements("Simulation").Elements("CDIgnoreList")
                             .Elements("SCArray").Elements("CollisionPair").Elements())
                    if ((string?)side.Element("NodeID") is { } id && affectedParents.Contains(id) &&
                        bool.TryParse((string?)side.Element("WithChildren"), out var include) && include)
                        throw Error("confirm collisionPairs explicitly before extending excluded branch " + id);
            if (affectedParents.Count != 0 && schema.Descendants().Any(e => e.Ancestors().Take(161).Count() > 160))
                throw Error("tree too deep");
            if (removed.Count == 0) return;
            foreach (var e in machine.Descendants().Where(n => !n.HasElements))
            {
                var value = (Value(e) ?? e.Value).Trim();
                if (value.Length == 0) continue;
                if (removed.Contains(value) || value.Contains('[') &&
                    Regex.Matches(value, @"[\p{L}_][\p{L}\p{N}_.-]*").Any(m => removed.Contains(m.Value)))
                    throw Error("dangling reference in " + Id(e));
                if (removedAddresses.Count > 0 && e.AncestorsAndSelf().Any(x => Id(x) is
                    "ApproachRule" or "ReturnRule" or "ToolChangeMachineState" or "ApproachRefPoints" or "ReturnRefPoints" or "ApproachCommands"
                    or "ReturnCommands" or "DetailedApproachRules" or "DetailedReturnRules") &&
                    Regex.Matches(value, @"[A-Za-z][A-Za-z0-9_]*").Any(m => removedAddresses.Contains(m.Value) ||
                        m.Value == "XY" && (removedAddresses.Contains("X") || removedAddresses.Contains("Y"))))
                    throw Error("retired address in " + Id(e));
            }
        }
    }
}
