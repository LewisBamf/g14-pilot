# Third-party code and licence

G14 Pilot contains code ported from **G-Helper** (https://github.com/seerge/g-helper), which is licensed under the
**GNU General Public License v3.0**:
- the ASUS ACPI call format and device IDs (`Sensors/AsusAcpiReader.cs`, `Control/AsusAcpiControl.cs`)
- the lid display layout and USB messages (`Laptop/Lid.cs`, originally from Starlight, https://github.com/vddCore/Starlight), the keyboard light, battery, screen and graphics switches (`Laptop/*.cs`), and the rules for matching drivers (`Laptop/DriverCheck.cs`)
- the PawnIO wrapper, Ryzen SMU commands and CPU detection (`Smu/*.cs`)

`Smu/RyzenSMU.bin` is the compiled PawnIO "RyzenSMU" module as distributed with G-Helper (from the PawnIO.Modules project, LGPL-2.1).
It runs inside the separately installed **PawnIO** driver by namazso (https://pawnio.eu).

Because of the GPL-3.0 code, G14 Pilot as a whole is distributed under GPL-3.0 (see `LICENSE`). That is fine for personal use;
if you ever share it, share the source with it.


## PresentMon

The installer bundles Intel's PresentMon console application (https://github.com/GameTechDev/PresentMon), MIT licence, Copyright (C) 2017-2024 Intel Corporation, unmodified, in the `tools` folder with its licence text. G14 Pilot runs it to read frame times.

## DejaVu Sans

The letters on the lid display (`Laptop/LidFont.cs`) are made from DejaVu Sans Bold (https://dejavu-fonts.github.io), Copyright (c) 2003 Bitstream, Inc. and the DejaVu contributors, used under its free licence.
