using System.ComponentModel;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string TreeContract =
        "Объект {name,group?,nodes,submachines?,machineDimensions?,collisionPairs?,equipment?,toolChange?,floorCS?,visual?,assembly?,drawingDimensions?,leads?,latheConnectors?,machineSettings?}. group: Milling (по умолчанию), Turning, MillTurn, Swiss, Robot, WireEDM. " +
        "machineSettings — группы arcs, interpolation, tcpm, indexed5Axis, localCS, origins, simulation, assembly, radiusCompensation, toolFrame, robot и массивы coolants, chucks. Поля через list_machine_settings. " +
        "Корень {id:'Base',kind:'base'}. Далее {id,parent,kind,origin?:[x,y,z]}. Для параметрической привязки допустима поправка originOffset:[x,y,z]. " +
        "kind fixed, linear, rotary, tool или workpiece. У оси обязательны address, direction:[x,y,z], min, max. " +
        "Для ведомой оси вместо address задайте drive:{source:'ID узла',ratio:-2,offset:10}. Координата равна ratio * координата источника + offset. " +
        "Для линейной связи разных типов задайте ratioUnit: degPerMm или mmPerDeg. min и max покрывают весь ход, home и design вычисляются. Командуйте только ведущей осью. " +
        "Нелинейный привод drive:{source:'AxisC',law:{type:'sine',amplitude:10,frequency:1,phaseDeg:0,offset:0}}. " +
        "Допустимы law:{type:'table',points:[[0,0],[1,2],[2,1]]}, law:{type:'polynomial',coefficients:[0,1,2]} и law:{type:'expression',expression:'2*sin(pi*x/180)'}. В формуле x — координата источника, sin/cos/tan и asin/acos/atan в радианах, доступны sqrt, pi, e, + - * / ^. " +
        "В XML синус от прямого или линейно связанного входа на ползун передаётся тремя поворотами. Для нелинейного поворота, таблицы или каскада " +
        "задайте положительный drive.xmlTolerance в мм для ползуна или в градусах (меньше 180) для поворота. MCP подберёт звенья на всём конечном ходе независимой оси или откажет. " +
        "Предпросмотр показывает заданный закон, проверка CH учитывает приближение. Альтернатива drive.outputAddress создаёт " +
        "отдельную ось, для которой нужно извне задавать вычисленные axisPositions. XML сам эту связь не воспроизводит. " +
        "home и design по умолчанию 0, control CNC, Indexed или Manual, channel по умолчанию 1. " +
        "У оси допустимы increment, hasBrake, priority, order, rapidFeed, у rotary supportShortestPathRotation. У tool допустим toolType MillTool, LatheCutter или Both. " +
        "Вместо toolType у TToolHolderNode можно задать applications из MillTool, JetCutter, Cutter6D, Welder, AdditiveTool, LatheCutter, Gripper, HeatTreatment, Painter, Wire. visibleWithTool у рамы или оси — ID держателя. " +
        "latheConnectors:[{id,owner,kind:mainChuck|subChuck|turret,caption?,origin?,rotation?,fixedLocation?,calibrated?}] для свободных мест установки. " +
        "floorCS:{origin?,rotation?,toolActivated?}, visual:{palette? из list_visual_palettes,color?,nodes?:[{id,color}]}, color равен [r,g,b] от 0 до 1 либо 'model'. " +
        "drawingDimensions:[{view:Front|Side|Top,orientation?:Auto|Horizontal|Vertical,first:[x,y,z],second:[x,y,z],offset?,lineColor?,textColor?,lineWidth?,textSize?}]. " +
        "leads:{approach?:[{name,command или avoidCollisions:true}],retract?:[...],heavyAxes?}. Для Robot assembly:{parallelJoints23?,connectedJoints34?,connectedJoints46?,connectedJoints56?}. " +
        "Револьвер: rotary со stations вместо min и max, адрес T. Позиции 0..stations-1. У tool укажите toolAxis (ID револьвера) и toolAxisValue (индекс). " +
        "У оси допустимы scale (1 или -1, у независимых вращательных суставов Robot без stations также другие ненулевые коэффициенты), parameterId, у rotary unlimited:true вместо min/max. " +
        "В origin допустимы ссылки [MachineDimensions.Name] на числа из machineDimensions. " +
        "У tool задаются holderClass (TToolHolderNode, TMillToolHolder, TLatheCutterHolder) и toolAxis. " +
        "У держателя обязателен number (для TLatheCutterHolder необязателен), доступны spindleAxis (id оси), defaultClampId, inverseRotationDirection, holderType (LeftLatheSpindle или RightLatheSpindle). Для tool доступны xAxis, yAxis, zAxis. " +
        "Для шпинделя другой ветви у workpiece укажите externalSpindle:true. " +
        "У workpiece номер и канал служат для предпросмотра, рабочий канал указывайте в submachines. " +
        "Для fixed и держателей допустим rotation:[rx,ry,rz] вокруг неподвижных X,Y,Z. " +
        "Узлы кроме держателей допускают image:{path,sha256,allowEmptyAxis?,frame?}. " +
        "frame по умолчанию local для OSD в системе узла. Для OSD в общей системе станка укажите " +
        "machineDesign при позе design или machineHome при позе home. Координаты в мм, углы в градусах. " +
        "submachines: массив {id,toolNode,workpieceNode,channel,caption?,xAxis?,yAxis?,zAxis?,toolAxis?,originG54BaseNode?}. " +
        "Ссылки на узлы по id. В каждой субмашине допустимы approach и retract как массивы адресов осей. " +
        "Для type TrevisanSubMachine нужен uAxis. Для SubMachine5x нужны r1Axis,r2Axis. Допустимы originG54:[x,y,z] и inverseAutoLcs. Для совместного хода X и Y используйте XY. " +
        "equipment:[{connector,selector,emptyNode,activeNode,branches:[id],mechanism?}], connector и корни ветвей fixed. " +
        "Профили mechanism: MachineEquipment (по умолчанию), MultiToolHead, RotaryTable1Axis, RotaryTable2Axes. " +
        "Для штатной структуры используйте native:true в настройках генератора головки или позиционера. " +
        "Селектор можно вложить в другую ветвь. toolChange:{positions:{адрес:значение},mode?:Auto|Anyway|DoNotUse,outputMode?:RefPoint|Machine|Tooltip}. " +
        "Вместо nodes штатный автомат: {name,swiss:{layout?:A|B|C|D|JSL,maxD,maxZ,thickness,axes:{X1:{min,max,home?,design?,control?,increment?,hasBrake?},Y1,Z1,C1,X2,Z2,C2,Y2?,B?},bCenter?:[x,y,z],tools:[{group,slot,number,origin:[x,y,z]}]},toolChange,images?,collisionPairs?}. " +
        "Группы LatheTools, ODDriveTools, AxialTools, CounterTools по 9 мест, SubTools 5. Нумерация с 1. Для B нужен bCenter. images по Schema и AxisX1 и др., frame local. Предпросмотр осей без унаследованных гнёзд. " +
        "collisionPairs:[{node1,node2,withChildren1?,withChildren2?}] заменяет список исключений из контроля столкновений. " +
        "Флаги захвата дочерних узлов по умолчанию false. Только явно согласованные исключения.";

    [McpServerTool(Name = "preview_machine_kinematics", ReadOnly = true, Idempotent = true),
     Description("Проверить своё дерево без шаблона и рассчитать локальные и мировые матрицы одной позы. " +
        "Не читает OSD, не запускает CAM и не моделирует переходы между позами.")]
    public static string PreviewMachineKinematics(
        [Description(TreeContract)] JsonElement definition,
        [Description("Значения по адресам, например {\"X1\":15,\"B\":30}. Остальные оси в home.")] JsonElement? positions = null,
        [Description(RobotInputContract)] JsonElement? robotInput = null,
        [Description("Исходные зависимости из compile_coupled_drives. Позу определяют команды ведущих осей. " +
            "Ведомые вычисляются по формулам без приближения XML и возвращаются в coupledPositions по ID узла.")]
        JsonElement? coupledDrives = null, CancellationToken cancellationToken = default)
    {
        var tree = KinematicTree.ForPreview(definition, out var xml);
        var mapper = new RobotCommands(tree, xml, robotInput);
        positions = mapper.Convert(positions);
        Dictionary<string, double>? derived = null;
        if (coupledDrives is { } drives)
            (positions, derived) = new KinematicCoupledDrive.Evaluator(tree, drives, cancellationToken).Evaluate(positions);
        return JsonSerializer.Serialize(KinematicPoses.Preview(tree, positions, mapper.Report, derived), JsonSerializerOptions.Web);
    }

    [McpServerTool(Name = "create_kinematic_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать своё дерево или адаптировать локальный шаблон в отдельном временном каталоге. Создаёт XML, " +
        "копии привязанных OSD и по запросу CH. Можно начать без геометрии. Группа Swiss не наследует " +
        "технологические правила Swiss Type A. Не устанавливает станок и не проверяет его в CAM.")]
    public static Task<string> CreateKinematicDraft(
        [Description(TreeContract + " Или {name,template:{path,sha256,expand?,baseSha256?}|{standard,sha256,expand?},images:{ID:{path,sha256,allowEmptyAxis?}},properties?:[{path,value}],equipmentSelections?:[{id,activeNode}],edits?:[],machineSettings?,axes?:[{id,min?,max?,home?,design?,control?,increment?,hasBrake?,priority?,order?,address?}],machineDimensions?,holders?,submachines?,toolChange?,collisionPairs?,floorCS?,visual?,assembly?,drawingDimensions?,leads?,latheConnectors?}. " +
            "Получите template через inspect_kinematic_template или inspect_standard_template. Для явного AbstractMachine применяются по порядку edits с op add(parent,nodes без Base), mount(parent,branch) в конце для установки автономной ветви {name,group?,nodes с Base и image на потомках,equipment?} в системе родителя, move(id,parent), remove(id,subtree?), frame(id,origin,rotation), dimensionLink(id,coordinate X/Y/Z,dimension Group.Name), bindRail(id,parameter ExtAxis1Pos..ExtAxis6Pos) для свободной направляющей робота, visualRotation(id,rotation [rx,ry,rz] в градусах для VisMatrix робота), axis(id,channel?,direction?,scale?,rapidFeed?), image(id,enabled), visibility(id,holder или null), clone(id,count,center?:{origin,rotation},axes?:shared или [{ID:shared либо {parameter,address}}] по одной карте на каждую подвижную копию,reuseImages?:true для переноса привязок OSD), linkedCopies(id,count,bakeFrame?) для конечной оси с нулевой матрицей и общим параметром или неподвижной детали (bakeFrame=true переносит позу детали или сдвиг ползуна в OSD последней правкой), caption(id,value), value(path,value из fields). " +
            "В submachines задайте id и operation update (по умолчанию), add, replace или remove. Для штатных классов передайте properties по каталогу inspect_standard_template(id). Для числового value допустим объект {formula} с исходным x и ссылками [Путь] до правок либо [new:Путь] после расчёта зависимостей этой пачки. В XML записывается число. Для правок дерева используйте template из inspect_standard_template(id,expand:true). " +
            "Доверенный XML AbstractMachine, AbstractMillMachine, AbstractWireEDMMachine, AbstractArticulatedRobot или SwissLathe2ChannelTemplate. ID родителя ImageFile, оси по ID параметра, holders и submachines по id. " +
            "Сохраняет исходные исключения при отсутствии collisionPairs. Для исходных CH нужен generateCh либо " +
            "hulls:{ID:{path,sha256}} для исходных пар OSD и CH без изменения геометрии.")] JsonElement definition,
        [Description("Создать CH для поверхностей встроенным генератором MCP. По умолчанию выключено.")] bool generateCh = false,
        [Description("Создать переносимый ZIP с XML и всеми его OSD и CH. По умолчанию выключено.")] bool createArchive = false,
        [Description("Лимит вершин CH при generateCh=true. 1 — 128, 2 — 256.")] int chPreset = 1,
        [Description("Записать версию формата 19.0.0.5 и контрольную сумму SchemeContentHash, перечитать XML, OSD и CH, сверить ссылки и хеши в MCP. Не запускает редактор и не присваивает подпись производителя.")] bool editorReady = false,
        [Description("Максимум выпуклых оболочек CH на модель при generateCh=true. От 1 до 64. Для пазов и отверстий попробуйте 8 или 16.")] int chMaxHulls = 1,
        CancellationToken cancellationToken = default,
        [Description("Зависимости нескольких адресов в формате drives из compile_coupled_drives. Передайте исходное дерево с независимыми осями.")] JsonElement? coupledDrives = null,
        [Description("Сохранить исходные законы явного дерева в комментарии XML для restore_kinematic_drives. Локальные пути к моделям исключены.")] bool preserveDriveSource = true) => Run(cancellationToken, () =>
            WriteKinematicDraft(definition, generateCh, createArchive, chPreset, editorReady, chMaxHulls, cancellationToken,
                coupledDrives: coupledDrives, preserveDriveSource: preserveDriveSource));

    private static async Task<object> WriteKinematicDraft(JsonElement definition, bool generateCh, bool createArchive,
        int chPreset, bool editorReady, int chMaxHulls, CancellationToken cancellationToken,
        StepImageDirectory? destination = null, List<StepImageDirectory>? created = null,
        (Guid Id, KinematicPlan Plan)? prepared = null, IReadOnlyDictionary<string, string>? additionalArchiveFiles = null,
        JsonElement? coupledDrives = null, bool preserveDriveSource = false,
        KinematicCoupledDrive.Compilation? compiledDrives = null)
    {
        if (chPreset is not (1 or 2) || chMaxHulls is < 1 or > 64 || !generateCh && (chPreset != 1 || chMaxHulls != 1))
            throw new McpException("KINEMATIC_CH_PRESET");
        var guid = prepared?.Id ?? Guid.NewGuid();
        string id = "MM_" + guid.ToString("N");
        var authored = definition;
        var coupling = compiledDrives ?? (coupledDrives is { } drives ? KinematicCoupledDrive.Expand(definition, drives, cancellationToken) : null);
        if (coupling != null) definition = coupling.Definition;
        var plan = prepared?.Plan ?? await PrepareKinematics(definition, id, guid, generateCh, cancellationToken, editorReady);
        var source = preserveDriveSource && authored.TryGetProperty("nodes", out var originalNodes) &&
            (coupling != null || originalNodes.EnumerateArray().Any(n => n.TryGetProperty("drive", out _)))
            ? new ArchiveSource(authored) : null;
        if (editorReady && definition.TryGetProperty("swiss", out _) && !plan.Bindings.ContainsKey("AxisX1"))
            throw new McpException("KINEMATIC_EDITOR_X1_REQUIRED: images.AxisX1 requires an OSD. For an empty axis use allowEmptyAxis=true.");
        var doc = plan.Doc;
        var collisionPairs = KinematicCollisions.Inspect(doc);
        var folder = destination ?? StepImageDirectory.CreateKinematicDraft();
        StepImageDirectory? images = null;
        StepImageDirectory? linkedProjectDirectory = null;
        try
        {
            var files = new List<object>();
            var hulls = new List<SwissHulls.Result>();
            var transforms = plan.Transforms;
            var assets = new Dictionary<string, string>(StringComparer.Ordinal);
            var links = doc.Descendants("ImageFile").Where(e => !string.IsNullOrEmpty((string?)e.Attribute("DefaultValue")))
                .ToDictionary(e => (string)e.Attribute("DefaultValue")!);
            foreach (var (nodeId, image) in plan.Bindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (images == null)
                {
                    images = folder.CreateImagesFolder();
                    created?.Add(images);
                }
                var bytes = await Snapshot(image.Path, image.Sha256, cancellationToken);
                var originalBytes = bytes;
                if (bytes.Length < 105) throw new McpException($"OSD_INVALID: {nodeId}");
                bool empty = MachineTools.IsMetadataOnly(bytes, new OsdLines(), cancellationToken);
                if (empty && !image.AllowEmptyAxis) throw new McpException($"OSD_NO_PRIMITIVES: {nodeId}");
                if (!empty && transforms.TryGetValue(nodeId, out var delta))
                    bytes = OsdRigid.Apply(bytes, delta, cancellationToken);
                source?.Bind(nodeId, originalBytes, bytes, cancellationToken);
                string hash = Hash(bytes);
                string name = nodeId + ".osd";
                images.Write(name, bytes, hash);
                assets.Add("Images/" + name, hash);
                files.Add(new { nodeId, model = "Images/" + name, sourceSha256 = image.Sha256,
                    sha256 = hash, sourceFrame = image.Frame, metadataOnly = empty });
                if (plan.OriginalHulls.TryGetValue(nodeId, out var original))
                {
                    var matrix = SwissHulls.ValidateOsd(bytes, cancellationToken);
                    byte[] ch = await Snapshot(original.Path, original.Hash, cancellationToken, ".ch", limit: ChWorker.ChLimit);
                    ChStream.Summary summary;
                    try { summary = SwissHulls.Verify(ch, matrix, cancellationToken, preset: null, editorRoundoff: editorReady); }
                    catch (McpException error) { throw new McpException($"{error.Message}: {nodeId}"); }
                    images.Write(nodeId + ".ch", ch, original.Hash);
                    hulls.Add(new($"Images/{nodeId}.ch", hash, original.Hash, summary));
                    links[@"Images\" + name].SetAttributeValue("CHFileName", $@"Images\{nodeId}.ch");
                }
                else if (generateCh && !empty && OsdExchange.Read(bytes, cancellationToken, out _).surfaceVertices >= 3)
                {
                    var placed = new Dictionary<string, byte[]> { [nodeId] = bytes };
                    hulls.AddRange(await SwissHulls.Generate(images, [nodeId], placed, cancellationToken, chPreset, chMaxHulls));
                    links[@"Images\" + name].SetAttributeValue("CHFileName", $@"Images\{nodeId}.ch");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (source != null) StoreDriveSource(doc, source, coupledDrives, assets, generateCh, chPreset, chMaxHulls);
            var xml = editorReady ? KinematicEditor.SerializeForEditor(doc) : KinematicEditor.Bytes(doc);
            if (source != null && xml.Length > LinksXmlLimit)
                throw new McpException("KINEMATIC_DRIVE_SOURCE_SIZE: use preserveDriveSource=false or save an MMA project");
            int? restoredNodes = null;
            DraftAssets? restoredAssets = null;
            object? linkedEditorRoundTrip = null;
            string filename = id + ".xml", sha256 = Hash(xml);
            folder.Write(filename, xml, sha256);
            foreach (var hull in hulls) assets.Add(hull.Model, hull.Sha256);
            if (editorReady)
            {
                string savedPath = Path.Combine(folder.Path, filename);
                var saved = await Snapshot(savedPath, sha256, cancellationToken, ".xml", limit: LinksXmlLimit);
                restoredNodes = KinematicEditor.Check(definition, guid, doc, saved, editorReady: true);
                restoredAssets = await ReadDraftAssets(LoadDraftXml(saved), savedPath, cancellationToken, assets);
                if (HasLinkedEditorMetadata(doc))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (linkedEditorRoundTrip, linkedProjectDirectory) = WriteLinkedEditorProject(savedPath, saved, sha256, assets);
                }
            }
            KinematicArchive.Result? archive = null;
            if (createArchive)
            {
                if (additionalArchiveFiles != null)
                    foreach (var (file, hash) in additionalArchiveFiles) assets.Add(file, hash);
                archive = await KinematicArchive.Create(folder.Path, id, sha256, assets, cancellationToken);
            }
            var draft = new
            {
                format = "mm.kinematic-draft/1", id, plan.Name, plan.Group, folder = folder.Path,
                plan.XmlType, plan.XmlGroup, collisionPairs, collisionsChecked = false,
                path = Path.Combine(folder.Path, filename), sourceSha256 = sha256,
                plan.Nodes, plan.Axes, plan.NonlinearDrives, plan.RequiresExternalCoordination,
                coupledDrives = coupling?.Drives, driveSourceEmbedded = source != null,
                bakedImageFrames = definition.TryGetProperty("template", out _) ? plan.Transforms : null,
                submachines = doc.Descendants("SubMachinesList").Elements().Count(),
                inheritsSwissSubmachines = plan.XmlType == "SwissLathe2ChannelTemplate",
                editorWarning = plan.XmlType == "AbstractMachine" && plan.XmlGroup == "LatheMilling" &&
                    doc.Descendants("SubMachinesList").Elements().Any() ? SplitEditorWarning : null,
                pathBodies = definition.TryGetProperty("template", out _) ? Array.Empty<KinematicPathBody>() :
                    hulls.Select(h => new KinematicPathBody(Path.GetFileNameWithoutExtension(h.Model),
                        Path.Combine(folder.Path, h.Model), h.Sha256, h.SourceOsdSha256)).ToArray(),
                images = files, hulls, archive, machineCoreVerified = false, editorVerified = false,
                editorRoundTrip = editorReady ? new { restoredNodes, scope = "standaloneXml",
                    targetVersion = KinematicEditor.TargetVersion, producer = "MachineMakerMcp",
                    contentHashVerified = true, visualFilesLoaded = restoredAssets!.Images.Count > 0, assets = restoredAssets.Report } : null,
                camVerified = false, motionChecked = false
            };
            if (linkedEditorRoundTrip == null) return draft;
            var result = JsonSerializer.SerializeToNode(draft, JsonSerializerOptions.Web)!.AsObject();
            result["linkedEditorRoundTrip"] = JsonSerializer.SerializeToNode(linkedEditorRoundTrip, JsonSerializerOptions.Web);
            return result;
        }
        catch
        {
            linkedProjectDirectory?.Cleanup();
            images?.Cleanup();
            folder.Cleanup();
            throw;
        }
    }
}
