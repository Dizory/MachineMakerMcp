# Встроенные кинематические компоновки MCP

Вызовите `inspect_standard_template` без ID. Раздел `builtin` перечисляет семь
токарных и пять двухканальных Swiss-компоновок. Вызов с выбранным ID возвращает
`definition` для `preview_machine_kinematics` или `create_kinematic_draft`.
Передайте это поле целиком. Для токарных вариантов
`generate_lathe_layout(layout, settings)` позволяет сразу изменить ходы, монтажные
смещения, инструментальные позиции и положения смены инструмента.

Swiss ID имеют вид `Swiss/A`, `Swiss/B`, `Swiss/C`, `Swiss/D`, `Swiss/JSL`.
Схемы используют переключение направлений и адресов по layout из генератора
Swiss MCP. Примеры имеют условные размеры, ходы и позицию одного резца. В C и D
пример включает Y2, ось B отключена во всех пяти вариантах. Для конкретного
станка задайте измеренные параметры, состав осей и инструментов. Черновик Swiss
наследует `SwissLathe2ChannelTemplate` в целевой среде. Получение definition,
предварительный расчёт позы и выпуск черновика в MCP работают без чтения
внешнего XML и запуска CAM.

Раздел `standaloneRoutes` перечисляет автономные способы построения. Для
фрезерного станка вызовите `generate_milling_geometry` с ID из `millingLayouts`.
`inspect_standard_template` с этим ID также возвращает `template` с SHA-256
явной схемы, рассчитанной внутри MCP. Для проволочно-эрозионного станка
`generate_wire_edm_geometry` строит черновик с четырьмя осями X, Y, U, V.
Оба генератора возвращают `draftArguments` для `create_kinematic_draft`.

Идентификаторы из `templates` и `robotLayouts` помечены
`requiresInstalledDeclarations`. Они загружают XML из настроенного каталога
и сохраняют проверку хеша. Для `SwissLathe2ChannelTemplate` автономный
вариант выбирается по отдельному ID `Swiss/<layout>`.

Для фирменных роботов используйте `standaloneRobotProfiles` из `inspect_standard_template` и `generate_robot_layout` с `robotProfile`. Компоновка принимает геометрию модели, правила фирменного TCP и заданные пользователем связи суставов. См. [описание входных параметров](ROBOT-AXIS-LAYOUT.md#фирменный-профиль-без-установленного-шаблона).
