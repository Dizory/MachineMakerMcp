using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MachineMakerMcp;

if (args is ["--step-worker" or "--step-osd-worker" or "--step-bodies-worker", var version, var digest])
{
    Environment.ExitCode = StepWorker.Run(version, digest, args[0] != "--step-worker", args[0] == "--step-bodies-worker");
    return;
}

if (args is ["--swiss-worker" or "--swiss-facet-worker" or "--swiss-osd-worker" or "--swiss-skeleton-worker"])
{
    try { await SwissWorker.Run(args[0]); }
    catch (Exception ex) when (ex is not OutOfMemoryException)
    {
        Console.Error.WriteLine(ex switch
        {
            InvalidDataException { Message: SwissWorker.PrecisionError } or
                ModelContextProtocol.McpException { Message: SwissWorker.PrecisionError } => SwissWorker.PrecisionError,
            InvalidDataException { Message: SwissWorker.DimensionPrecisionError } or
                ModelContextProtocol.McpException { Message: SwissWorker.DimensionPrecisionError } => SwissWorker.DimensionPrecisionError,
            InvalidDataException { Message: SwissWorker.HolderPrecisionError } or
                ModelContextProtocol.McpException { Message: SwissWorker.HolderPrecisionError } => SwissWorker.HolderPrecisionError,
            InvalidDataException e when e.Message is EditorBuild.Error or "CAM_PATH_REQUIRED" => e.Message,
            InvalidDataException e when SwissLinearLimits.IsWorkerError(e.Message) => e.Message,
            System.Text.Json.JsonException or ModelContextProtocol.McpException => "SWISS_DRAFT_PROFILE",
            InvalidDataException => "SWISS_READBACK_FAILED",
            _ => "SWISS_WORKER_FAILED"
        });
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--milling-worker"])
{
    try { await MillingWorker.Run(); }
    catch (Exception ex) when (ex is not OutOfMemoryException)
    {
        string code = ex switch
        {
            ModelContextProtocol.McpException e when MillingCard.IsError(e.Message) => e.Message,
            InvalidDataException e when MillingWorker.IsReferenceError(e.Message) => e.Message,
            InvalidDataException e when MillingCollisionPairs.IsError(e.Message) => e.Message,
            InvalidDataException e when e.Message is "MILLING_INPUT_REJECTED" or "OSD_DIGEST_MISMATCH"
                or "LAYOUT_FORMAT" or EditorBuild.Error or MillingInventory.Error
                or "CAM_PATH_REQUIRED" or "MILLING_RESOURCES_INVALID" or "POSE_MISMATCH"
                or "OSD_CONTENT_MISMATCH" => e.Message,
            ModelContextProtocol.McpException { Message: "LAYOUT_MANIFEST_MISMATCH" } => "LAYOUT_MANIFEST_MISMATCH",
            System.Text.Json.JsonException or ModelContextProtocol.McpException => "MILLING_INPUT_REJECTED",
            _ => "MILLING_WORKER_FAILED"
        };
        Console.Error.WriteLine(code);
        Environment.ExitCode = 1;
    }
    return;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args, DisableDefaults = true, ContentRootPath = AppContext.BaseDirectory
});
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddMcpServer(options =>
{
    options.ServerInstructions = "Для автономной справки вызовите mm_knowledge_list(). Найдите точное совпадение " +
        "кода диагностики в codes или выберите тему по ID или заголовку. Передайте её ID в mm_knowledge(id). " +
        "Перед выбором пары для исключения из контроля столкновений откройте тему machine.collision_pairs. " +
        "В audit_machine_files смотрите collisionPairs. В create_kinematic_draft задавайте definition.collisionPairs " +
        "только для согласованных исключений. Не расширяйте их на потомков без явного указания. " +
        "Для автономной работы с OSD начните с inspect_osd_mesh и inspect_osd_snaps. " +
        "Файл команды ImportGeometries импортируйте через import_geometries_manifest. Несколько OSD с размещениями объединяет group_osd. " +
        "Создавайте .mmm через create_mmm_mechanism, сборку .mma через create_mma_project. Для чтения механизма начните с inspect_mmm_mechanism. " +
        "Для независимых B1/B2 используйте явное дерево generate_split_swiss_layout и includeScheme=true. Вызов rebuild_archive_mechanism меняет оси и machineSettings сразу в новом архиве и XML. Изменения осей и отдельных полей settings из копии переносит merge_archive_axis_edits. Список полей и соответствие архиву даёт list_machine_settings. " +
        "Шаблон с деревом от inspect_standard_template передавайте в parentProfile. Для Heavy Duty и Palletizing используйте generate_specialized_robot_layout. " +
        "Команды preview_archive_kinematics и export_archive_scheme работают в системе одного механизма. archivePose фиксирует все оси в редакторе. Для привода вращения от линейной оси можно явно включить rotaryDriver с пересчётом 1° в редакторе на 1 мм команды. " +
        "Исходное определение из архивов MCP восстанавливает reopen_archive_definition. После сохранения Swiss из .mma в XML через MM19 примените restore_swiss_archive_settings для возврата утраченных параметров осей. " +
        "Форматы контроллеров описаны в inspect_robot_controller_formats. Для поиска по настроенному HTTP-каталогу PLM используйте search_plm_postprocessors. " +
        "Проверьте schemeOnly, чтобы сохранить отдельно параметры исходной XML-схемы. Для встроенной компоновки выберите autonomousId из inspect_standard_template. " +
        "Перед правкой копии связанных ветвей в редакторе используйте prepare_linked_editor_roundtrip, после правки — restore_linked_editor_roundtrip. " +
        "Для проекта .mma начните с inspect_mma_project. Отдельные модели выдаёт extract_mma_assets. Изменения по id и исходному значению записывает edit_mma_project в новую копию. " +
        "Используйте transform_osd для поворота и переноса без потери привязок, " +
        "export_osd_to_sc и import_sc_to_osd для сетки без плагинов. При возврате неизменённой геометрии " +
        "передавайте originalPath и originalSha256 для сохранения исходных привязок. " +
        "Для строго проверяемого возврата с поворотом или переносом дополнительно задайте deltaRowMajor. " +
        "Сохраняйте пустые оси в дереве. Для OSD только с метаданными укажите allowEmptyAxis=true " +
        "в соответствующей записи items инструмента create_osd_package. " +
        "Для повторного открытия пакета используйте inspect_osd_package с сохранённым manifestSha256. " +
        "Указывайте placementFrame только при известной системе координат.\n" +
        "Для произвольной схемы задайте явное дерево в preview_machine_kinematics, затем передайте " +
        "тот же definition в create_kinematic_draft. STEP даёт геометрию, связи осей задаются отдельно. " +
        "Токарный станок по размерам создавайте через generate_lathe_geometry, ряды гнёзд через generate_turret_rows. " +
        "Для подвижных кулачков задайте dimensions.jawTravel. Для отдельного патрона используйте generate_lathe_chuck. " +
        "Для инструментальной плиты используйте generate_tool_block, для стола с люлькой generate_workpiece_positioner. " +
        "Для монтажа ветви с OSD в копию XML завершите edits операцией mount с parent и branch. " +
        "Последовательного робота задайте через generate_robot_layout. Для согласованных поз робота, рельса и позиционера используйте solve_robot_layout_path, для захвата — generate_parallel_gripper. Для команд панели передайте robotInput в предпросмотр и проверки CH. " +
        "Заменить штатные гнёзда одного револьвера можно через replaceExisting=true. " +
        "Для подвижных копий с общими адресами используйте clone с axes=shared или linkedCopies для одной оси без потомков. " +
        "Для связанных ветвей используйте linkedBranchCopies, для зависимых свойств — bindValue. Перед сохранением явной схемы вызовите auto_setup_kinematics. Применяйте только выбранные fixIds. В leads.generateDefaults запрашивайте штатные правила подвода и отвода. " +
        "Для пересчёта суставов используйте convert_robot_joint_coordinates. Калибровка по измеренным точкам доступна через fit_robot_base и fit_robot_tcp_from_points. Для паллетайзера с плоскими звеньями используйте solve_palletizing_wrist_position, для стандартного шестиосевого робота со сферическим запястьем solve_spherical_wrist_robot_pose. " +
        "Маршрут конвейера читайте через inspect_sectional_conveyor, новый комплект создавайте через create_sectional_conveyor. " +
        "Для расчёта положения TCP по замерам используйте calibrate_robot_tcp, для полной рамы с измеренными направлениями — calibrate_robot_tcp_frame. Каталог встроенных профилей TCP доступен через calculate_native_robot_tcp без аргументов. " +
        "Для штатной двухканальной схемы задайте definition.swiss вместо nodes. Для раздельной головки Swiss вызовите generate_split_swiss_layout с settings.mode=manual или independent. " +
        "Для редактирования осей такой схемы в режиме Swiss вызовите create_swiss_editor_project. В MM19 открывайте только pages[].path, затем сведите сохранённые XML через merge_swiss_editor_project. " +
        "Для револьвера задайте stations, " +
        "для съёмного узла equipment, для ведомой оси drive. При editorReady=true MCP повторно читает XML и проверяет его структуру и SchemeContentHash без запуска редактора. " +
        "Для составной CH задайте generateCh=true и chMaxHulls от 1 до 64. Для составной головки вызовите generate_multi_head. " +
        "Для сборки ячейки используйте assemble_kinematic_cell. На сменном выходе задайте activeModule. Автономные маршруты и профили роботов перечисляет inspect_standard_template без ID. Для проволочного станка используйте generate_wire_edm_geometry с axisCount 2 или 4. Для Generic Robot JSON используйте inspect_robot_spec и create_robot_spec. Нативный Delta создаёт generate_native_delta_robot, его XML читает inspect_native_delta_scheme. " +
        "Для подбора осей используйте solve_kinematic_pose или solve_kinematic_path, для Delta вызовите solve_delta_kinematics. Для нескольких замыканий используйте solve_closed_kinematics, для XML с одним ведущим адресом — compile_kinematic_linkage, с несколькими независимыми адресами — compile_multi_input_linkage. " +
        "Настройки станка описаны в list_machine_settings. Проверки держателей выполняют validate_lathe_kinematics и validate_milling_kinematics. Для наладки оси по опорам вызовите align_kinematic_axis. Движение грузов считает preview_conveyor_motion. Отчёт с проекциями создаёт create_kinematic_report. " +
        "Для переноса отдельных параметров осей из копии MM19 используйте transfer_editor_axis_edits. Для редактирования XML с локальными OSD и CH вызовите reopen_kinematic_draft с SHA-256 и передайте draftArguments в create_kinematic_draft. Для чтения только XML используйте inspect_kinematic_template. Для штатной компоновки используйте inspect_standard_template. " +
        "Проверьте позу явного XML после правок в preview_kinematic_template. Для смены активной оснастки задайте equipmentSelections. " +
        "Передайте полученный template и привязки images в create_kinematic_draft. Явное дерево меняйте через definition.edits, каналы через submachines. " +
        "У штатного класса смотрите properties. Для изменения структуры вызовите inspect_standard_template с expand=true. " +
        "Для стороннего MMA или MMM используйте open_native_archive, для правки свойств save_native_archive, для структуры edit_native_graph с requireSynchronized=true, если нужна синхронизация авторского дерева. Для восстановления из AdditionalData используйте recover_graph_project. Переносимый шаблон из деклараций создаёт compile_template_declarations. " +
        "Для расчёта движения в MCP сохраните явное дерево с exactMotion=true и используйте sample_archive_motion. В редакторе поза будет фиксированной. Для замкнутых механизмов используйте solve_closed_motion или сохраните closedMotion в MMA или MMM без includeScheme. Для экспорта траектории из явного дерева используйте export_kinematic_motion_xml. Для правки обеих B в MM19 вызовите prepare_archive_editor_roundtrip, используйте editorProject.path и перенесите сохранённый XML через merge_archive_editor_roundtrip. Для одних пределов можно использовать swissLimits.path и merge_archive_axis_edits. " +
        "Для аппроксимации нелинейного привода в XML задайте drive.xmlTolerance в мм для ползуна или в градусах для поворотной оси. " +
        "Для нелинейной связи задайте drive.law. Для нескольких ведущих осей передайте coupledDrives из compile_coupled_drives в предпросмотр или сборку. Формулы из XML восстанавливает restore_kinematic_drives. При requiresExternalCoordination=true XML не управляет ведомой осью автоматически. " +
        "Для проверки всех активных пар передайте pathBodies как bodies в check_kinematic_collisions. " +
        "Смотрите coverageComplete и separationProven. Для одной пары используйте check_kinematic_path. " +
        "Чтобы проверить участки между позами при линейном изменении координат осей, передайте continuous=true. " +
        "Проверяйте sweep.separationProven и статусы участков. unresolved не исключает контакт. " +
        "Для своего доверенного STEP используйте inspect_step_source и convert_step_to_osd. Для разделения тел BREP задайте splitBodies=true. " +
        "Проверьте единицы и положение деталей до назначения image узлам дерева. Для геометрии в общей " +
        "системе станка задайте image.frame по позе сборки. Для переноса комплекта включите createArchive. " +
        "Для контрольного Swiss Type A с ручной B вызовите prepare_swiss_control_example " +
        "с splitHead=true и acceptanceSetup=true. Для сборки передайте assemblyArguments целиком " +
        "в assemble_swiss_osd_package, затем headAuditArguments из сборки в audit_machine_files. " +
        "Только после успешной сверки осей, моделей и трёх поз контрольного примера передайте " +
        "controlChPairArguments из сборки в check_ch_pair. Это статическая проверка. " +
        "Для своих двух OSD используйте splitHead=true и customHead. Сначала передайте previewArguments " +
        "в preview_swiss_osd_package. Не переносите контрольные позы на другую геометрию.";
}).WithMessageFilters(filters => filters.AddIncomingFilter(MillingCollisionPairs.HandleInvalidText))
  .WithStdioServerTransport().WithToolsFromAssembly();
using var host = builder.Build();
if (args is ["--self-test"])
{
    Console.WriteLine(MachineTools.Version);
    return;
}
if (args.Length == 0) LegacyUpdateFeed.Migrate();
try { await host.RunAsync(); }
finally { await StepTools.EndSession(); }
