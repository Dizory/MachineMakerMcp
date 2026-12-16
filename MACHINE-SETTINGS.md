# Параметры станка и проверка держателей

`list_machine_settings` показывает каталог доступных ключей, их типы, варианты значений и путь в XML. `inspect_kinematic_template` показывает в `machineSettings` распознанные явные значения конкретного станка. Наследуемые значения и выражения не раскрываются в константы.

## Файлы и система координат робота

В группе `machineSettings.files` поле `postprocessor` записывает `SPPFile`, а `interpreter` записывает `SNCIFile`. Используйте относительный путь или префикс `$(PROGRAM_PERSONAL)`, `$(PROGRAM_COMMON_DOCUMENTS)` либо `$(SUPPLEMENT_FOLDER)`. Для постпроцессора допустимы расширения .sppx, .spp и .dll. MCP только сохраняет текст ссылок. Он не загружает, не исполняет и не упаковывает эти файлы. В целевой установке они должны существовать.

В группе `machineSettings.robot` поле `wcsAxis` указывает XML ID линейной оси базы, например `Rail` для рельса из `generate_robot_layout`. Задание оси включит `moveWcsWithBase`. Значение `moveWcsWithBase=false` снимает привязку. Указывайте фактическую ось рельса, её родительская ветвь не должна содержать поворотных осей.

## Запись и повторная правка

Передайте `machineSettings` внутри `definition` в `create_kinematic_draft`. Поддерживаются явное дерево, встроенный Swiss и правка шаблона. Для существующего станка вызовите `reopen_kinematic_draft`, затем добавьте нужные поля в `draftArguments.definition.machineSettings`. Передавайте только изменённые значения. MCP пишет новый комплект и сохраняет остальные параметры исходного XML.

Пример фрагмента `definition` для настройки интерполяции, TCPM, системы координат и первого канала СОЖ.

```json
{
  "machineSettings": {
    "arcs": {"xy": true, "zx": true, "division": "Quadrants", "maxRadiusMm": 250},
    "interpolation": {"polar": true, "cncPolar": true, "cylindrical": true, "cncCylindrical": false},
    "tcpm": {"available": true, "defaultOn": false, "workpieceZero": true},
    "indexed5Axis": {"toolTip": true, "coordinateAxes": false},
    "localCS": {"positioning": "Turn", "sequence": "ZYX", "degrees": true},
    "origins": {"first": 54, "step": 1, "prefix": "G"},
    "coolants": [{"number": 1, "supported": true, "name": "Water", "switchTime": 0.5}]
  }
}
```

| Группа | Настройки |
| --- | --- |
| `assembly` | `developer` задаёт разработчика, `priority` приоритет, `reordering` порядок обработки (`NoReorder`, `ToolChanges` или `SwissLathe`) |
| `arcs` | `enabled`, плоскости `xy`, `yz`, `zx`, разбиение `division`, ограничения `minLengthMm` и `maxRadiusMm`, пространственные дуги `spatial`, `minDistanceMm`, `reorientation`, `middleOrientation` |
| `interpolation` | `polar` и `cylindrical` задают доступность. `cncPolar` и `cncCylindrical` указывают поддержку на ЧПУ. `rapidInside` и `startFromC0` задаются отдельно |
| `indexed5Axis` и `tcpm` | Независимые флаги компенсации `toolTip`, `workpieceZero`, `coordinateAxes`. В `tcpm` также есть `available`, `defaultOn` и `disableIfOverturn` |
| `localCS` | `defaultState`, `positioning`, `spatial`, `sequence`, `movableAxes`, `degrees`, `moveWithTable`, `rotationLaw`, `turningLaw`, `rotatableWCS` |
| `origins` | `prefix`, `first`, `step`, `newForPart` |
| `robot` | `wristToleranceDeg` задаёт допуск сингулярности запястья. `redundantAxis` выбирает общий профиль редактора MM19 и схемы CAM 19. `swapToolAndWorkpieceFrames` меняет местами выходные системы инструмента и детали. Группа доступна для станков Robot |
| `chucks` | Список настроек установленного оборудования патронов. Каждая запись содержит `mechanism` и `lathePlane` |
| `simulation` | `toolChange`, `revolutionBodies`, `method`, `resolution`, `gougeToleranceMm`, `checkSpindleDirection`, `activePartOnly` |
| `radiusCompensation` | Подход по нормали `normalApproach` и порог острого угла `sharpCornerDeg` от 0° до 180° |
| `toolFrame` | `format` задаёт вид представления ориентации инструмента. `machineStateFlags` и `contactNormal` отвечают за вывод признаков состояния и нормали в точке контакта |
| `coolants` | Список каналов с уникальным номером `number` от 1 до 20. Задайте хотя бы одно из полей `supported`, `name`, `switchTime` |

Для метода моделирования предусмотрены `smSolid`, `smVoxel` и `smVoxel5d`. Для разрешения доступны `srLow`, `srStandard` и `srHigh`. MCP записывает их в `Simulation_Method` и `Simulation_Resolution`. Допуск `gougeToleranceMm` должен быть положительным. Режимы вывода рамы и остальные перечисления можно запросить через `list_machine_settings`.

Недопустимый ключ, повторный номер, отрицательное время, неположительный максимальный радиус или попытка заменить выражение скаляром останавливают запись. Согласуйте выбранные режимы с возможностями стойки и постпроцессора. Флаг в XML сам по себе не реализует соответствующие команды ЧПУ.

Для плоскости точения передайте, например, `"chucks":[{"mechanism":"ChuckEquipment","lathePlane":"PlaneXY"}]` внутри `machineSettings`. Поле `mechanism` принимает уникальный ID установленного оборудования либо полный путь от `Schema`, который возвращает инспекция. Допустимы `PlaneXZ` и `PlaneXY`. Запись хранится в `MechanismParameters/LathePlane` на узле `TMachineEquipmentBaseNode` под разъёмом патрона, в том числе внутри его селектора. В явном дереве сначала задайте ветвь через `equipment` и пометьте её разъём через `latheConnectors`. Для повторной правки используйте путь из инспекции и новое значение.

## Токарная проверка

`validate_lathe_kinematics` получает явное `definition`, узел патрона `chuckNode`, а также необязательные `positions` и `toolPoints`. Например, передайте `chuckNode:"MainSpindle"` и `toolPoints:{"Tool2":[5,0,0],"Tool3":[0,0.2,0]}`. Точки задаются в миллиметрах в локальных системах этих держателей. Без `toolPoints` измеряются только начала активных держателей.

Для каждого гнезда MCP проверяет назначение линейных X/Z, индексирует револьвер с учётом `toolAxisValue` и инверсии, затем вычисляет TCP в системе патрона. В режиме `cartesian` проверяется координата Y для `PlaneXZ` и Z для `PlaneXY`. По умолчанию допуск составляет 0,001 мм. При использовании именно рамы разъёма MM19 задайте `frameConvention:"mm19Chuck"`. Для неё в `PlaneXZ` проверяется локальный X с допуском 0,0002 мм, в `PlaneXY` локальный Y с допуском 0,0001 мм. Допуск можно переопределить через `toleranceMm`. Явный аргумент `lathePlane` имеет приоритет. Если его опустить, проверка использует плоскость ближайшего оборудования патрона в ветви `chuckNode` или `PlaneXZ` при отсутствии настройки. Поле `planeSource` указывает источник значения.

В ответе смотрите `tools[].atStation`, `tcpInChuckMm`, `signedOffsetMm` и `diagnostics`. Состояние `review` требует проверить отклонение, назначения осей или исходные данные.

## Фрезерная проверка

`validate_milling_kinematics` получает явное `definition` группы `Milling`, `toolNode`, `workpieceNode`, при необходимости `positions` и `addresses` в порядке X, Y, Z. В выбранной позе MCP проверяет знак движения инструмента относительно детали, масштаб, ориентацию базиса XYZ и взаимную ориентацию рам. Для оси стола направление учитывается с обратным знаком.

В `issues` различаются отклонения `mismatch` и случаи `uncheckable`, когда узел недоступен, обе стороны движутся общей осью или расчёту мешает зависимый привод. Для наклонной головы выберите опорную позу с соосными рамами. Обе проверки выполняются внутри MCP, не изменяют модель и не запускают CAM.
