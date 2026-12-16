using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    internal sealed record Built(XElement Root, Dictionary<string, byte[]> Assets, string[] SchemeOnly, XElement? Scheme = null)
    {
        internal Dictionary<int, ArchiveSource> Sources { get; init; } = [];
    }

    internal static JsonElement SchemeInput(JsonElement definition, out bool subAxial)
    {
        subAxial = false;
        if (definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("robotClass", out _))
            return RobotArchiveSchemeInput(definition);
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("swiss", out var swiss) ||
            swiss.ValueKind != JsonValueKind.Object) return definition;
        if (swiss.TryGetProperty("axialSide", out var side))
            subAxial = KinematicTree.ReadText(side, "swiss.axialSide") switch
            {
                "main" => false, "sub" => true,
                _ => throw new McpException("MMM_SWISS_AXIAL_SIDE: expected main or sub")
            };
        else if (!definition.TryGetProperty("submachines", out _)) return definition;
        // The two-channel SC template inherits its own channels and a single axial block.
        var source = JsonNode.Parse(definition.GetRawText(), documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
        source.Remove("submachines");
        source["swiss"]!.AsObject().Remove("axialSide");
        return JsonSerializer.SerializeToElement(source);
    }

    // Keep the editor graph parametric. The independent scheme must carry
    // channel references and the actual side of the axial holders explicitly.
    internal static JsonElement ExportDefinition(JsonElement definition, out bool explicitSwiss)
    {
        var native = SchemeInput(definition, out var subAxial);
        explicitSwiss = subAxial || definition.TryGetProperty("swiss", out _) &&
            definition.TryGetProperty("submachines", out _);
        return explicitSwiss ? ProjectSwissScheme(definition) : KinematicRobotLayout.DrivenFromArchive(native);
    }

    internal static async Task<Built> Build(JsonElement definition, bool generateCh, CancellationToken token,
        bool includeScheme = false, JsonElement? archivePose = null, bool rotaryDriver = false, bool exactMotion = false,
        bool splitSwissGraph = false, ArchiveClosureSetup? closedMotion = null, JsonElement? coupledDrives = null)
    {
        var authorInput = definition;
        KinematicCoupledDrive.Compilation? coupling = null;
        if (coupledDrives is { } laws)
        {
            if (!includeScheme && !exactMotion || splitSwissGraph || closedMotion != null ||
                definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("nodes", out _) ||
                definition.TryGetProperty("robotClass", out _) ||
                definition.TryGetProperty("group", out var group) && group.ValueKind == JsonValueKind.String && group.GetString() == "Robot")
                throw new McpException("MMM_COUPLED_DRIVES: use an explicit machine tree and includeScheme or exactMotion.");
            // A fixed project uses the authored target frames and the exact law
            // at the requested pose, even if a separate XML uses a bounded fit.
            if (includeScheme) coupling = KinematicCoupledDrive.Expand(definition, laws, token);
            if (!archivePose.HasValue && !exactMotion) definition = coupling!.Definition;
        }
        var tree = KinematicTree.ForPreview(SchemeInput(definition, out var subAxial), out var xml);
        if (tree.Nodes.Length == 0 || tree.Nodes.Length > 512) throw new McpException("MMM_NODE_COUNT");
        if (closedMotion != null)
        {
            if (includeScheme) throw new McpException("MMM_CLOSED_MOTION: XML cannot execute arbitrary closure equations. Use includeScheme=false.");
            exactMotion = true;
            archivePose = closedMotion.SolvePose(tree, archivePose, token);
        }
        if (exactMotion)
        {
            if (rotaryDriver || tree.Nodes.Any(n => n.Drive?.OutputAddress != null))
                throw new McpException("MMM_EXACT_MOTION: supply authored laws without rotaryDriver or outputAddress");
            archivePose ??= JsonSerializer.SerializeToElement(new { });
        }
        if (archivePose.HasValue && (!(includeScheme || exactMotion) || archivePose.Value.ValueKind != JsonValueKind.Object ||
            tree.NativeSwiss || tree.Group == "Robot" || closedMotion == null && !coupledDrives.HasValue && !tree.Nodes.Any(n => n.Drive != null)))
            throw new McpException("MMM_FIXED_POSE: supply includeScheme and an explicit driven machine tree.");
        var commands = archivePose.HasValue && coupledDrives is { } formula
            ? new KinematicCoupledDrive.Evaluator(tree, formula, token).Evaluate(archivePose).Positions : archivePose;
        var projection = commands.HasValue ? KinematicPoses.Solve(tree, commands).ToDictionary(p => p.Node.Id) : null;
        var authored = tree;
        bool linked = includeScheme && projection == null && !tree.NativeSwiss && tree.Group != "Robot" &&
            tree.Nodes.Any(n => n.Drive != null);
        if (splitSwissGraph && (tree.Group != "Swiss" || tree.NativeSwiss || projection != null ||
            tree.Nodes.Any(n => n.Drive != null) || rotaryDriver))
            throw SplitSwissError("expected independent Swiss axes without archivePose or adapters");
        var recipe = new ArchiveSource(authorInput) { FixedPose = archivePose, ExactMotion = exactMotion, SplitSwissGraph = splitSwissGraph,
            ClosedMotion = closedMotion, CoupledDrives = coupledDrives };
        if (rotaryDriver && !linked)
            throw new McpException("MMM_ROTARY_DRIVER: use includeScheme and a driven tree without archivePose");
        if (linked)
        {
            tree = KinematicDriveExport.Expand(tree);
            if (rotaryDriver) tree = AddRotaryDrivers(tree, recipe);
            if (tree.Nodes.Length > 512) throw new McpException("MMM_NODE_COUNT");
        }
        var nativeDrives = linked ? LinkedArchiveDrives(tree) :
            projection == null ? NativeArchiveDrives(tree) : new Dictionary<string, KinematicNode>();
        var parts = tree.Nodes.Where(n => n.Kind is not ("tool" or "workpiece")).ToArray();
        Unit owner = (tree.NativeSwiss ? "Swiss" : tree.Group) switch
        {
            "Swiss" when splitSwissGraph => new Swiss(),
            "Swiss" when !tree.NativeSwiss && (includeScheme || exactMotion) => new Lathe(),
            "Swiss" => NewSwiss(tree),
            "Robot" => NewRobot(tree, parts, definition),
            "Turning" or "MillTurn" => new Lathe(),
            "Milling" or "WireEDM" => new Mill(),
            _ => throw new McpException("MMM_GROUP")
        };
        owner.Caption = tree.Name;
        var nodes = new Dictionary<string, Part>(StringComparer.OrdinalIgnoreCase);
        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var transforms = linked ? KinematicDriveExport.ImageTransforms(authored, tree) : KinematicPoses.ImageTransforms(tree);
        int axis = 0;
        long remaining = 480L * 1024 * 1024;
        foreach (var n in tree.Nodes)
        {
            token.ThrowIfCancellationRequested();
            var parent = n.Parent is null ? null : nodes.GetValueOrDefault(n.Parent);
            if (n.Parent != null && parent == null) throw new McpException("MMM_PARENT: " + n.Id);
            var parentBasis = !tree.NativeSwiss && n.Parent is { } parentId
                ? KinematicXml.InverseBasis(tree.Nodes.First(p => p.Id == parentId)) : Identity();
            if (n.Kind is "tool" or "workpiece")
            {
                string id = n.Kind == "workpiece" ? "TWorkpieceHolderNode" :
                    n.HolderClass == "TToolHolderNode" ? n.ToolType switch
                    {
                        "LatheCutter" => "TLatheCutterHolder",
                        "Both" => "TCustomHolderNode",
                        _ => n.Applications == null ? "TMillToolHolder" : "TCustomHolderNode"
                    } : n.HolderClass;
                Use[] uses = id switch
                {
                    "TWorkpieceHolderNode" => [],
                    "TLatheCutterHolder" => [Use.LatheCutter],
                    "TWireHolder" => [Use.Wire],
                    "TGripper" => [Use.Gripper],
                    "TJetCutterHolder" => [Use.JetCutter],
                    "TCutter6DToolHolder" => [Use.Cutter6D],
                    "TWeldingToolHolder" => [Use.Welder],
                    "TAdditiveToolHolder" => [Use.AdditiveTool],
                    _ => [Use.MillTool]
                };
                if (n.Applications != null) uses = n.Applications.Select(Enum.Parse<Use>).ToArray();
                if (n.ToolType == "Both") uses = [Use.MillTool, Use.LatheCutter];
                var seat = new Socket(parent!, n.Id)
                {
                    Location = new(KinematicPoses.Multiply(parentBasis, KinematicPoses.JointMatrix(n, 0, false))),
                    ConnectorApplication = new(id, uses)
                };
                seat.Parameters[SocketKey.ConnectorSCTypeId] = new(n.Id);
                if (n.Kind == "tool") seat.Parameters[SocketKey.ExternalToolNumber] = new(n.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                parent!.ConnectionPlaces.Add(seat);
                if (owner is Machine machine) machine.Connectors.Add(seat);
                continue;
            }
            Part part = owner is Swiss ? NewSwissPart(owner, n) : new Part(owner, n);
            if (projection != null) part.Location = new(projection[n.Id].Local);
            // The archive animates rotary joints about local Z. Keep the tool/child
            // frame in author coordinates by undoing this basis at outgoing sockets.
            if (n.Kind == "rotary") part.Location = new(KinematicPoses.Multiply(part.Location.Values, KinematicXml.Basis(n)));
            owner.Nodes.Add(part);
            nodes.Add(n.Id, part);
            var incoming = new Socket(part, n.Parent == null ? "Base" : n.Id + " In");
            part.ConnectionPlaces.Add(incoming);
            if (parent == null) owner.IncomingBaseConnectionPlace = incoming;
            else
            {
                var parentPlace = new Socket(parent, n.Id + " Out") { Location = new(parentBasis) };
                parent.ConnectionPlaces.Add(parentPlace);
                // A clone receives the donor's raw coordinate. Its pose is evaluated in its
                // own frame using the donor's zero and the follower's signed multiplier.
                var motion = linked && nativeDrives.TryGetValue(n.Id, out var master)
                    ? n with { Min = master.Min, Max = master.Max, Home = master.Home, Design = master.Design,
                        Unlimited = master.Unlimited } : n;
                incoming.Connection = parentPlace.Connection = (projection == null ? n.Kind : "fixed") switch
                {
                    "linear" => new Slide(parentPlace, incoming, motion),
                    "rotary" => new Turn(parentPlace, incoming, motion),
                    _ => new Rigid(parentPlace, incoming)
                };
            }
            if (projection == null && n.IsMotion && !nativeDrives.ContainsKey(n.Id))
            {
                if ((n.Channel < 1 && owner is not Swiss) || new[] { n.Min, n.Max, n.Design, n.Home }.Any(x => !float.IsFinite((float)x)))
                    throw new McpException("MMM_AXIS_RANGE: " + n.Id);
                part.AxisParameters = new(n, ++axis);
                owner.JointsDirections.Add(part, new(n.Direction));
            }
            if ((!linked && nativeDrives.ContainsKey(n.Id)) || n.Image is not { } image) continue;
            if (remaining <= 0) throw new McpException("MMM_SIZE");
            var bytes = await OsdTools.Snapshot(image.Path, image.Sha256, token, limit: (int)Math.Min(remaining, 128 * 1024 * 1024));
            var original = bytes;
            if (!tree.NativeSwiss && transforms.TryGetValue(n.Id, out var transform))
                bytes = OsdRigid.Apply(bytes, transform, token);
            recipe.Bind(n.Id, original, bytes, token);
            var summary = OsdExchange.Read(bytes, token, out _);
            if (!AssemblyTools.IsRigid(summary.matrixRowMajor)) throw new McpException("MMM_IMAGE_MATRIX: " + n.Id);
            if (summary.metadataOnly && !image.AllowEmptyAxis) throw new McpException("MMM_EMPTY_OSD: " + n.Id);
            string key = $"Images\\part-{nodes.Count:D4}";
            assets.Add(part.VisualModel.FileName = key + ".osd", bytes);
            remaining -= bytes.Length;
            part.VisualModel.Location = new(summary.matrixRowMajor);
            if (generateCh && !summary.metadataOnly)
            {
                var hull = ChWorker.Generate(bytes, 2, token).Data;
                if ((remaining -= hull.Length) < 0) throw new McpException("MMM_SIZE");
                assets.Add(part.VisualModel.CHFileName = key + ".ch", hull);
            }
        }
        if (linked) ApplyLinkedArchiveDrives(owner, nodes, nativeDrives, tree);
        else
        {
            ApplyNativeArchiveDrives(owner, nodes, nativeDrives);
            foreach (var (id, donor) in nativeDrives) recipe.BindClone(id, donor.Id);
        }
        if (splitSwissGraph) CompleteSplitSwiss(owner, tree, nodes, xml);
        else if (owner is Swiss) CompleteSwiss(owner, tree, nodes, xml, subAxial);
        if (tree.Group == "Robot") CompleteRobot(owner, tree, nodes, assets, generateCh, ref remaining, token);
        using var buffer = new MemoryStream();
        new DataContractSerializer(typeof(Unit), AdditionalRobotTypes()).WriteObject(buffer, owner);
        buffer.Position = 0;
        var graph = XElement.Load(buffer);
        if (graph.Descendants().Any(n => n.Ancestors().Take(62).Count() >= 62))
            throw new McpException("MMM_READER_DEPTH: the editor permits a graph depth of 64");
        string[] schemeOnly = definition.EnumerateObject().Select(p => p.Name)
            .Where(s => s is not ("name" or "group" or "nodes" or "swiss" or "images" or "robotClass" or "deltaRodSpacingMm" or "deltaArmCount" or "deltaNativeFrames")).ToArray();
        if (projection != null) schemeOnly = [..schemeOnly, "nodes.motion"];
        if (includeScheme)
            (recipe.Draft, recipe.CompiledScheme) = owner is ArchivedDelta
                ? await AssemblyArchive.WriteDeltaScheme(graph, graph, assets, generateCh, token)
                : await OsdTools.CompileArchiveScheme(authorInput, Guid.Parse(owner.GUID), generateCh, token, coupledDrives, coupling);
        recipe.SchemeOnly = schemeOnly;
        return new(graph, assets, schemeOnly, xml.Root!.Element("SCType")) { Sources = { [0] = recipe } };
    }
}
