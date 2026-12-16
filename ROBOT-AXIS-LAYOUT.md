# Явные четырёх- и пятиосевые схемы и калибровка базы

`Robot4Axes` и `Robot5Axes` — абстрактные базовые классы, отсутствующие в списке классов для импорта Generic Robot. Для них используйте `create_robot_spec` с `outputFormat: "explicitTree"`. В ответе `nativeGenericRobotSpec` равен `false`. Объект `draftArguments` передайте в `create_kinematic_draft`. Для проверки позы передайте `draftArguments.definition` и `robotInput` в `preview_machine_kinematics`. Граф описывает прямую кинематику последовательных вращательных суставов с внутренними координатами осей. Геометрию можно привязать через поля `image`.

```json
{
  "outputFormat": "explicitTree",
  "specification": {
    "name": "Четырёхосевой макет",
    "class": "Robot4Axes",
    "base": {
      "referencePoints": {
        "origin": [100, 200, 300],
        "xPoint": [100, 300, 300],
        "xyPoint": [0, 205, 300]
      }
    },
    "joints": [
      {"axis": {"point":[0,0,20], "direction":[0,0,1]}, "min":-180, "max":180},
      {"axis": {"point":[0,0,40], "direction":[0,1,0]}, "min":-120, "max":120},
      {"axis": {"point":[100,0,40], "direction":[0,1,0]}, "min":-120, "max":120},
      {"axis": {"point":[200,0,40], "direction":[1,0,0]}, "limits":false}
    ],
    "flange": {"point": [250,0,40]},
    "tcp": {"origin": [0,0,50]}
  }
}
```

Для `Robot5Axes` задайте пять суставов. Точки суставов и фланца выражены в системе базы при `designTime`. Углы суставов задаются в градусах, линейные размеры в мм. При `limits: false` ось имеет неограниченный ход, а `min` и `max` опускаются. TCP задаётся в системе фланца. Если `tcp` пропущено, точка TCP совпадает с фланцем. Импорт штатного Generic Robot по-прежнему принимает конкретные классы, включая `Palletizing` и `Scara4Axes`.

## Опорные точки

`calibrate_robot_base(referencePoints)` принимает `origin`, `xPoint` на стороне положительной оси X и `xyPoint` на стороне положительной оси Y в плоскости XY. Все три точки выражаются в общей системе станка. Проекция вектора к `xyPoint` на плоскость, перпендикулярную X, задаёт +Y. Ось Z определяется правой тройкой. Совпадающие или почти коллинеарные опорные точки отклоняются.

Ответ содержит `base` с началом и углами вокруг фиксированных X, Y, Z в градусах, и `worldMatrix` 4×4 по строкам для столбцов координат. Передайте рассчитанное `base` в `generate_robot_layout` или в `create_robot_spec` для `explicitTree`. В этих инструментах также можно передать точки напрямую в `base.referencePoints`, как в примере.
