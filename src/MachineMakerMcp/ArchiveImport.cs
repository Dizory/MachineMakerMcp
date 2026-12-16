using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "reopen_mmm_mechanism", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Преобразовать поддержанный граф .mmm v2 в явные узлы definition с OSD для расчёта и выпуска XML. Для сохранения полного фирменного класса используйте edit_mmm_mechanism или create_mma_project.")]
    public static async Task<string> ReopenMmmMechanism(string path, string sourceSha256, CancellationToken cancellationToken) =>
        (await AssemblyArchive.Load(path, cancellationToken, true)).Reopen(sourceSha256, cancellationToken);
}

internal sealed partial class AssemblyArchive
{
    private string? Parameter(XElement item, string key)
    {
        var entries = Child(item, "Parameters")?.Elements() ?? [];
        return Child(Child(entries.FirstOrDefault(e => Child(e, "Key")?.Value == key), "Value"), "Value")?.Value;
    }

    // The native reader applies Position, Rotation and Scale after Matrix. Keep
    // the redundant matrix synchronized when one of those groups is edited.
    private static void RefreshFrames(IEnumerable<XElement> changed)
    {
        var frames=changed.Where(e=>e.Parent?.Name.LocalName is "Position" or "Rotation" or "Scale")
            .Select(e=>e.Parent!.Parent).OfType<XElement>().Distinct();
        foreach(var frame in frames)
        {
            if(Child(frame,"Matrix") is not { } matrix) continue;
            if(Child(frame,"Typed") is {HasElements:true}) throw Error("TYPED_FRAME");
            double Read(string group,string key)=> (double?)Child(Child(frame,group),key) ?? throw Error("FRAME");
            double x=Read("Rotation","x"),y=Read("Rotation","y"),z=Read("Rotation","z"),w=Read("Rotation","w");
            if(Math.Abs(x*x+y*y+z*z+w*w-1)>1e-6) throw Error("UNIT_QUATERNION");
            double[] m=[1-2*(y*y+z*z), 2*(x*y-z*w), 2*(x*z+y*w),0,
                2*(x*y+z*w),1-2*(x*x+z*z),2*(y*z-x*w),0,
                2*(x*z-y*w),2*(y*z+x*w),1-2*(x*x+y*y),0];
            for(int i=0;i<3;i++)
            {
                string axis="xyz"[i].ToString();
                double scale=Read("Scale",axis);
                if(scale==0) throw Error("FRAME_SCALE");
                m[i*4+3]=Read("Position",axis);
                for(int row=0;row<3;row++) m[row*4+i]*=scale;
            }
            for(int i=0;i<12;i++)
            {
                if(!double.IsFinite(m[i])) throw Error("FRAME");
                var cell=Child(matrix,$"m{i/4}{i%4}") ?? throw Error("FRAME");
                cell.SetValue(m[i]);
            }
        }
    }

    private static double[] LocationOf(XElement item)
    {
        var matrix = Child(Child(item, "Location"), "Matrix") ?? throw Error("FRAME");
        var result = new double[16];
        for (int i = 0; i < 16; i++)
            result[i] = (double?)Child(matrix, $"m{i / 4}{i % 4}") ?? throw Error("FRAME");
        if (!AssemblyTools.IsRigid(result)) throw Error("FRAME");
        return result;
    }

    internal string Reopen(string sha, CancellationToken token)
    {
        if (!digest.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        if (version != 2) throw Error("TREE_REQUIRES_V2");
        XElement root = xml.Root!;
        string type = TypeName(root);
        if (type == "Delta" && CopySource(0) is { } delta)
        {
            var extracted = StepImageDirectory.CreateKinematicDraft();
            try
            {
                var authored = ExtractSource(delta, extracted, token);
                if (!ArchiveGraph.IsDeltaRobotArchiveDefinition(authored)) throw Error("SOURCE_INVALID");
                if (ArchiveGraph.HasDeltaNativeFrames(authored))
                {
                    extracted.Cleanup();
                    return ImportNativeDeltaRobot(root, token);
                }
                var tree = KinematicTree.ForPreview(ArchiveGraph.SchemeInput(authored, out _));
                if (!tree.Nodes.Any(node => node.Image != null)) extracted.Cleanup();
                return JsonSerializer.Serialize(new
                {
                    schema = "mm.mechanism-tree/1", sourceSha256 = digest, mechanismType = type,
                    archiveArguments = new { definition = authored, includeScheme = delta.CompiledScheme != null },
                    solverArguments = ArchiveGraph.DeltaArchiveSolverArguments(tree, authored),
                    projection = "authoredDelta", editorVerified = false
                }, Json);
            }
            catch { extracted.Cleanup(); throw; }
        }
        if (type == "Delta") return ImportNativeDeltaRobot(root, token);
        if (CopySource(0)?.CoupledDrives != null) return RestoreDefinition(sha, 0, token);
        bool specialized = type is "Robot6AxesHeavyDuty" or "Robot6AxesFlexibleHeavyDuty" or "Palletizing";
        var authoredRobot = specialized ? CopySource(0) : null;
        // Prefer the separately pinned source when it records the authoring basis.
        if (authoredRobot != null || (
             (type == "SwissType2FBMachine" && CopySource(0)?.SplitSwissGraph == true) ||
             Child(root, "m_ClonedNodes")?.HasElements == true) && files.ContainsKey(ArchiveSource.SchemeEntry(0)))
        {
            var source = authoredRobot ?? SourceFor(sha, 0, out _);
            if (!specialized && source.CompiledScheme == null) throw Error("SOURCE_SCHEME_MISSING");
            var extracted = StepImageDirectory.CreateKinematicDraft();
            try
            {
                var authored = ExtractSource(source, extracted, token);
                var driven = KinematicRobotLayout.DrivenFromArchive(authored);
                var recovered = KinematicTree.ForPreview(driven);
                if (!recovered.Nodes.Any(n => n.Image != null)) extracted.Cleanup();
                return JsonSerializer.Serialize(new
                {
                    schema = "mm.mechanism-tree/1", sourceSha256 = digest, mechanismType = type,
                    sourceNames = recovered.Nodes.ToDictionary(n => n.Id, n => n.Id),
                    draftArguments = new { definition = driven },
                    archiveArguments = new { definition = authored, includeScheme = source.CompiledScheme != null, rotaryDriver = source.RotaryDrivers.Length > 0,
                        splitSwissGraph = source.SplitSwissGraph },
                    projection = "authoredMechanism", nativeMetadataPreserved = false, editorVerified = false
                }, Json);
            }
            catch { extracted.Cleanup(); throw; }
        }
        if (specialized) return ImportSpecializedRobot(root, type, token);
        string group = type switch
        {
            "MillingMachine" => "Milling",
            "LatheMillingMachine" => "MillTurn",
            "Robot6Axes" or "Cobot6Axes" or "Cobot7Axes" or "Scara4Axes" or "FixedObject" => "Robot",
            _ => throw Error("SPECIALIZED_GRAPH_USE_ARCHIVE")
        };
        var ids = Objects(root);
        var parts = Child(root, "Nodes")!.Elements().Select(n => Resolve(n, ids)).ToArray();
        if (parts.Length is 0 or > 512 || parts.Distinct().Count() != parts.Length) throw Error("TREE_NODES");
        var nativeDrives = ArchiveGraph.ReadNativeArchiveDrives(root, parts, e => Resolve(e, ids));
        parts = [..parts, ..nativeDrives.Keys];
        if (parts.Length > 512) throw Error("TREE_NODES");
        var keys = new Dictionary<XElement, string>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>();
        var nodes = new JsonArray();
        var images = files.Where(p => Asset(Key(p.Key))).ToDictionary(p => Key(p.Key), p => p.Value, StringComparer.OrdinalIgnoreCase);
        var folder = StepImageDirectory.CreateKinematicDraft();
        int fileNumber = 0, sequence = 0;
        string Id(string? text, string stem)
        {
            if (!string.IsNullOrEmpty(text))
            {
                try { KinematicTree.CheckId(text, "node"); if (reserved.Add(text)) return text; }
                catch (McpException) { }
            }
            string generated;
            do { generated = stem + (++sequence); } while (!reserved.Add(generated));
            return generated;
        }

        static bool Rotated(double[] m) => new[] { 0, 1, 2, 4, 5, 6, 8, 9, 10 }.Any(i => Math.Abs(m[i] - (i % 5 == 0 ? 1 : 0)) > 1e-8);
        static JsonNode Translation(double[] m) => new JsonArray(m[3], m[7], m[11]);
        static JsonNode Euler(double[] m) => JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(m))!;
        try
        {
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (Resolve(Child(part, "Owner"), ids) != root || (bool?)Child(part, "Enabled") == false ||
                    !string.IsNullOrWhiteSpace(Child(part, "LinkedAxisName")?.Value)) throw Error("TREE_UNSUPPORTED_NODE");
                string? caption = Child(part, "Name")?.Value;
                string key = Id(i == 0 ? "Base" : Parameter(part, "NodeSCTypeId") ?? caption, "Part");
                names[key] = caption ?? key;
                keys.Add(part, key);
            }
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                string key = keys[part];
                var sockets = Child(part, "ConnectionPlaces")?.Elements().Select(p => Resolve(p, ids)).ToArray() ?? [];
                XElement? incoming = null, mount = null;
                foreach (var socket in sockets)
                {
                    if (Child(socket, "Connection") is not { } link) continue;
                    var joint = Resolve(link, ids);
                    if (Child(joint, "Child") is not { } child || Resolve(child, ids) != socket) continue;
                    if (incoming != null) throw Error("TREE_MULTIPLE_PARENTS");
                    incoming = joint;
                    mount = Resolve(Child(joint, "Parent"), ids);
                }
                var item = new JsonObject { ["id"] = key };
                var frame = LocationOf(part);
                if (part == parts[0])
                {
                    if (incoming != null || Rotated(frame) || frame[3] != 0 || frame[7] != 0 || frame[11] != 0)
                        throw Error("TREE_BASE_FRAME");
                    item["kind"] = "base";
                }
                else
                {
                    if (mount == null || incoming == null || !keys.TryGetValue(Resolve(Child(mount, "Owner"), ids), out var parent))
                        throw Error("TREE_PARENT");
                    frame = KinematicPoses.Multiply(LocationOf(mount), frame);
                    string kind = TypeName(incoming) switch
                    {
                        "FixedConnection" => "fixed",
                        "LinearConnection" => "linear",
                        "RotaryConnection" => "rotary",
                        _ => throw Error("TREE_JOINT")
                    };
                    if (kind != "fixed" && Rotated(frame))
                    {
                        // A fixed frame before a local joint preserves its design orientation.
                        string pivot = Id(null, "MountFrame");
                        nodes.Add(new JsonObject
                        {
                            ["id"] = pivot,
                            ["kind"] = "fixed",
                            ["parent"] = parent,
                            ["origin"] = Translation(frame),
                            ["rotation"] = Euler(frame)
                        });
                        parent = pivot;
                        frame = ArchiveGraph.Identity();
                    }
                    item["parent"] = parent;
                    item["kind"] = kind;
                    item["origin"] = Translation(frame);
                    if (kind == "fixed") item["rotation"] = Euler(frame);
                    else
                    {
                        var axis = Resolve(Child(part, "AxisParameters"), ids);
                        var dir = Child(incoming, "Direction");
                        item["direction"] = kind == "rotary" ? new JsonArray(0, 0, 1) :
                            new JsonArray((double?)Child(dir, "x"), (double?)Child(dir, "y"), (double?)Child(dir, "z"));
                        item["address"] = Child(axis, "Address")?.Value;
                        item["scale"] = ((double?)Child(axis, "Scale") ?? 1) * ((bool?)Child(incoming, "IsInverted") == true ? -1 : 1);
                        item["channel"] = (int?)Child(axis, "Channel") ?? 1;
                        item["control"] = Child(axis, "Control")?.Value switch
                        {
                            "Continues" => "CNC",
                            "Manual" => "Manual",
                            "Indexed" => "Indexed",
                            _ => throw Error("TREE_CONTROL")
                        };
                        item["hasBrake"] = (bool?)Child(axis, "HasBrake") ?? false;
                        if (Child(axis, "Increment") is { } incr) item["increment"] = (double)incr;
                        if (kind == "rotary" && (bool?)Child(incoming, "IsLimitsEnabled") == false) item["unlimited"] = true;
                        else
                        {
                            item["min"] = (double?)Child(incoming, "Min");
                            item["max"] = (double?)Child(incoming, "Max");
                        }
                        item["home"] = (double?)Child(incoming, "Home") ?? 0;
                        item["design"] = (double?)Child(incoming, "DesignTimeValue") ?? 0;
                        if (kind == "rotary" && Child(axis, "SupportShortestPathRotation") is { } shortest)
                            item["supportShortestPathRotation"] = (bool)shortest;
                    }
                }
                if (Child(part, "VisualModel") is { } reference &&
                   Child(Resolve(reference, ids), "FileName")?.Value is { Length: > 0 } name)
                {
                    if (!images.TryGetValue(Key(name), out var bytes) || !name.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
                        throw Error("UNRESOLVED_ASSET");
                    var info = OsdExchange.Read(bytes, token, out _);
                    string filename = $"part-{++fileNumber:D4}.osd";
                    folder.Write(filename, bytes, info.sha256);
                    item["image"] = new JsonObject
                    {
                        ["path"] = Path.Combine(folder.Path, filename),
                        ["sha256"] = info.sha256,
                        ["allowEmptyAxis"] = info.metadataOnly
                    };
                }
                nodes.Add(item);
                foreach (var socket in sockets)
                {
                    if (Child(socket, "ConnectorApplication") is not { } appRef) continue;
                    var app = Resolve(appRef, ids);
                    if (Child(app, "Id")?.Value is not { Length: > 0 } appId || appId == "TDefaultHolderNode") continue;
                    bool tool = appId != "TWorkpieceHolderNode";
                    var location = LocationOf(socket);
                    var connector = new JsonObject
                    {
                        ["id"] = Id(Parameter(socket, "ConnectorSCTypeId") ?? Child(socket, "Caption")?.Value, "Port"),
                        ["kind"] = tool ? "tool" : "workpiece",
                        ["parent"] = key,
                        ["origin"] = Translation(location),
                        ["rotation"] = Euler(location),
                        ["number"] = int.TryParse(Parameter(socket, "ExternalToolNumber"),
                            NumberStyles.None, CultureInfo.InvariantCulture, out int num) && num >= 1 ? num : 1
                    };
                    if (tool)
                    {
                        if (appId is "TMillToolHolder" or "TLatheCutterHolder") connector["holderClass"] = appId;
                        else if (Child(app, "ToolTypes") is { HasElements: true } types)
                            connector["applications"] = JsonSerializer.SerializeToNode(types.Elements().Select(v => v.Value));
                        else throw Error("TREE_CONNECTOR");
                    }
                    nodes.Add(connector);
                }
            }
            ArchiveGraph.RestoreNativeArchiveDrives(nodes, keys, nativeDrives);
            var definition = JsonSerializer.SerializeToElement(new { name = Child(root, "Caption")?.Value, group, nodes });
            _ = KinematicTree.ForPreview(definition);
            var archiveDefinition = JsonNode.Parse(definition.GetRawText())!.AsObject();
            if (type == "Cobot6Axes") archiveDefinition["robotClass"] = type;
            if (fileNumber == 0) folder.Cleanup();
            return JsonSerializer.Serialize(new
            {
                schema = "mm.mechanism-tree/1",
                sourceSha256 = digest,
                mechanismType = type,
                sourceNames = names,
                draftArguments = new { definition },
                archiveArguments = type == "Cobot6Axes" ? new { definition = archiveDefinition } : null,
                projection = "explicitMotionAndGeometry",
                nativeMetadataPreserved = false,
                editorVerified = false
            }, Json);
        }
        catch { folder.Cleanup(); throw; }
    }
}
