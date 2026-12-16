# TiaMcp

MCP server for Siemens TIA Portal V21+ projects — reads and writes directly to TIA Portal via the Openness API, designed for a fast, LLM- and human-friendly workflow.

Special features that make TiaMcp fast for LLM's and human-readable friendly:
- STL is read/written as text AWL
- PLC tables are converted to/from Excel-compatible CSV
- HMI tables are converted to/from Excel-compatible CSV
- HMI alarms are converted to/from Excel-compatible CSV
- GRAPH is converted to/from compact text DSL (Domain Specific Language)

## Format reference

| Format / Language | File extension(s) | Read | Write |
|---|---|---|---|
| SCL | `.s7dcl` / `.s7res` | Yes | Yes |
| FBD | `.s7dcl` / `.s7res` | Yes | Yes |
| LAD | `.s7dcl` / `.s7res` | Yes | Yes |
| Global DB (`DATA_BLOCK`) | `.s7dcl` / `.s7res` | Yes | Yes |
| GRAPH (S7-GRAPH/SFC) | `.graph.il` | Yes | Partial |
| Instance-DB | `.s7dcl` + read-only `.interface.txt` (resolved member list) | Yes | Create-only |
| STL (whole-block) | `.awl` | Yes | Yes |
| STL (embedded in mixed FBD/LAD/SCL block) | `.stl-networks.awl` (or `.stl-networks.xml` fallback) + `.s7dcl`/`.s7res` | Yes | Through `.xml` only |
| UDT (PLC data type) | `.s7dcl` / `.s7res` | Yes | Yes |
| PLC tag table | `.csv`, Excel-compatible (synthesized) | Yes | Yes |
| HMI tag table (WinCC Unified) | `.csv`, Excel-compatible (synthesized) | Yes | Yes |
| HMI alarms (WinCC Unified) | `.csv`, Excel-compatible (synthesized) | Yes | Yes |
| Screen (WinCC Unified), incl. faceplates | `.screen.hmi.yml` with its text, font and script files: native Openness export on TIA Portal V21.1, the same files made from the object model on V21. Raw: `.json` (the object model) | Yes | Yes |
| Global script module (WinCC Unified) | `.js`, native Openness export | Yes | Read-only |
| PLC alarm text list (user list) | `.csv`, Excel-compatible (synthesized from TIA's Excel export) | Yes | Yes (existing lists) |
| PLC watch table, force table | `.csv`, Excel-compatible (synthesized from the Openness XML) | Yes | Yes (force table read-only) |
| Text list (WinCC Unified) | `.csv`, Excel-compatible (synthesized from TIA's YAML export) | Yes | Yes |
| Screen, screen template, pop-up screen (classic WinCC: Comfort/Advanced/RT Advanced) | `.screen.hmi.yml` with its text and font files, in the style of the Unified screens (converted from the Openness XML). Raw: `.xml` | Yes | Yes |
| Tag table, text list (classic WinCC) | `.xml`, native Openness XML | Yes | Yes |
| VB script (classic WinCC) | `.vbs` (the code, from the XML export), or `.xml` | Yes | Yes (new scripts from `.xml`) |
| Hardware configuration (whole project; TIA Portal V21.1 and later) | `Hardware.yml` + read-only `.tia.lock.json` (TIA Portal's names) and `.skipped.txt` (devices the export leaves out): native Openness export | Yes | Values only |
| Raw export of any block, UDT, PLC tag table or watch table, next to or instead of the formats above | `.xml`, SimaticML as Openness exports it | Yes | Yes |
| Fail-safe (F-) block, F-DB | `.s7dcl` / `.s7res` (readable view) + `.xml` | Yes | Through `.xml` (safety login needed) |

Each item line of `list_project` ends with the formats it can be read in, e.g. `tag table 'Tags' [csv, xml]`; pass such a line to `read_source_tree` to read those formats. A write uses the one format whose files were edited, and refuses an item edited in two.

All source is read and written as files in a [source tree](#source-tree) on disk, so an LLM reads only what it needs and edits with small diffs instead of passing whole blocks through its context.

## Prerequisites

- TIA Portal V21 or V21.1 installed, with Openness access enabled for your Windows user (Openness API group membership).
- .NET Framework 4.8.

### TIA Portal version

TiaMcp is built against the V21 Openness API and loads the newest API of the TIA Portal install it picks, from the Openness entries in the registry. A server only sees TIA Portal instances of that one version, so it picks, when it starts: the version in the environment variable `TIAMCP_TIA_VERSION` (`"21"`, `"21.1"`) if set; else the version of the running TIA Portal, when all running instances are one version; else the newest installed. `tia_connect`, `list_tia_instances` and `project_status` name the version in use and why; `list_tia_instances` and `tia_connect` also name running instances of another version. To switch versions, set the variable in the server's `env` and restart the server:

```json
"tia": { "command": "C:\\path\\to\\TiaMcp.Host.exe", "args": [], "env": { "TIAMCP_TIA_VERSION": "21.1" } }
```

A project from an older version (a V21 project open in V21.1) is converted when it is saved, after which older versions can't open it; its project file is renamed (`.ap21` becomes `.ap21_1`). `save_project` refuses that unless `saveAsNewVersion: true`; `save_project_as` saves a converted copy and leaves the original as it was.

## Building

```
dotnet build TiaMcp.sln
```

Produces `src\TiaMcp.Host\bin\Debug\net48\TiaMcp.Host.exe`, the MCP stdio server entry point. `dotnet test TiaMcp.sln` runs the unit tests (no TIA Portal needed).

## Registering with Claude Code

Copy [.mcp.json.example](.mcp.json.example) to `.mcp.json` and point `command` at wherever you extracted or built `TiaMcp.Host.exe`:

```json
{
  "mcpServers": {
    "tia": {
      "command": "C:\\path\\to\\TiaMcp.Host.exe",
      "args": []
    }
  }
}
```

## Tools

All MCP tools exposed by the server, grouped by area.

### Connection & project

| Tool | Purpose |
|---|---|
| `tia_connect` | Attach to an open project or Multiuser local session, or open one by path (`.apXX` or `.alsXX`). With several instances running it picks the one by the project it has open; pass `processId` (from `list_tia_instances`) when that isn't clear. `startPortal: true` starts the TIA Portal GUI when none is running and opens `projectPath` in it. When TIA Portal closes and reopens the project (a Multiuser check-in or refresh, another Openness client) or the server restarts, the next tool call attaches to it again by itself and says so |
| `list_tia_instances` | List running TIA Portal instances with no Openness prompt: PID, open project, GUI or not, and the attached Openness clients. Warns when the user isn't in the `Siemens TIA Openness` group |
| `project_status` | Report unsaved-changes state, author, last-saved info; for a Multiuser local session also whether the server has newer changes, and the marked objects. Openness can't refresh a local session: do that in the TIA Portal GUI |
| `save_project` / `save_project_as` | Save in place, or save a copy to a new folder; for Multiuser local sessions, save is local-only and Save As is unsupported. Saving a project from an older TIA Portal version converts it: `save_project` needs `saveAsNewVersion: true` for that (V21.1+) |
| `close_project` | Close the connected project; closing a Multiuser local session does not commit it to the server |
| `list_project` | List PLC and HMI software with their blocks (language, number and numbering mode such as `FB44 auto`, consistency), UDTs, tag tables and empty groups — names only, fast; filter by text, block number (`FB44`), numbering mode (`auto`/`fixed`) or software |

### PLC blocks

| Tool | Purpose |
|---|---|
| `create_plc_instance_db` | Create an instance-DB bound to an FB type, without writing its source |
| `delete_plc_block` | Delete a single block by name (any language, including GRAPH and instance-DBs) — recovery path for a block stuck INCONSISTENT |
| `rename_plc_block` | Rename an existing block (any language, including instance-DBs) in place — safe even with real dependents |
| `renumber_plc_blocks` | Give many blocks a fixed number (or automatic numbering) in one call, e.g. `Pump_Data = DB10`; swaps are ordered, taken numbers and blocks whose numbering TIA Portal fixes (error OBs) refused per block, `dryRun` previews. A renumbered DB starts with its start values after a download |
| `create_plc_group` / `delete_plc_group` / `rename_plc_group` | Manage block group folders |
| `compile` | Compile a PLC's or an HMI's software (WinCC Unified or classic), report errors/warnings with their path (block > network, screen > item > property) |

### PLC tag tables

| Tool | Purpose |
|---|---|
| `rename_plc_tag` | Rename a single tag, keeping references in blocks intact |
| `create_plc_tag_table` | Create a new, empty PLC tag table in a group (or the root) |
| `delete_plc_tag_table` / `rename_plc_tag_table` | Delete or rename a PLC tag table by name |
| `create_plc_tag_table_group` / `delete_plc_tag_table_group` / `rename_plc_tag_table_group` | Manage PLC tag table group folders |

### PLC watch tables

| Tool | Purpose |
|---|---|
| `delete_plc_watch_table` / `rename_plc_watch_table` | Delete or rename a watch table by name (a new CSV in the tree creates one) |
| `create_plc_watch_table_group` / `delete_plc_watch_table_group` / `rename_plc_watch_table_group` | Manage watch table group folders |

### PLC UDTs (data types)

| Tool | Purpose |
|---|---|
| `delete_plc_udt` / `rename_plc_udt` | Delete (fails if still used as a member type elsewhere), or rename, a UDT |
| `create_plc_udt_group` / `delete_plc_udt_group` / `rename_plc_udt_group` | Manage UDT group folders |

### HMI tags

| Tool | Purpose |
|---|---|
| `rename_hmi_tag` | Rename a single HMI tag, keeping references in alarms intact |
| `create_hmi_tag_table` | Create a new, empty HMI tag table in a group (or the root) |
| `delete_hmi_tag_table` / `rename_hmi_tag_table` | Delete or rename a WinCC Unified HMI tag table by name |
| `create_hmi_tag_table_group` / `delete_hmi_tag_table_group` / `rename_hmi_tag_table_group` | Manage HMI tag table group folders |

### HMI alarms

| Tool | Purpose |
|---|---|
| `delete_hmi_alarm_class` | Delete a WinCC Unified HMI alarm class by name (fails if an alarm still references it) |
| `delete_hmi_alarm` | Delete a discrete or analog HMI alarm by name |

### HMI screens and faceplates (WinCC Unified)

Screen content is read and written through the source tree; these tools manage screens and help with the JSON.

| Tool | Purpose |
|---|---|
| `delete_hmi_text_list` | Delete a WinCC Unified text list by name |
| `delete_hmi_screen` / `rename_hmi_screen` | Delete or rename a screen |
| `create_hmi_screen_group` / `delete_hmi_screen_group` / `rename_hmi_screen_group` | Manage screen group folders |
| `describe_hmi_item_type` | Properties, events and dynamization options per screen item type |
| `list_library_types` / `read_faceplate_type` | Project library types and versions / a faceplate's interface |

### Source tree (reading and writing all source)

| Tool | Purpose |
|---|---|
| `read_source_tree` | Export source to disk, folder structure mirroring the TIA Portal project tree — the whole project, or only the items or groups you name |
| `write_source_tree` | Write what was edited or added in the tree back into the project, refusing items changed in TIA Portal since they were read; dry-run preview |

Full argument descriptions are on each tool via MCP `[Description]` attributes — see `src\TiaMcp.Mcp\TiaTools.cs`.

## WinCC Unified screens

A screen is a folder `Screens/<group>/<name>/` with the files of TIA Portal V21.1's own screen export; a file that would be empty is absent:

| File | Holds |
|---|---|
| `<name>.screen.hmi.yml` | The screen: properties, layers, items, dynamizations, events, faceplate interfaces |
| `<name>.screen.TextLibrary.hmi.yml`, `<name>.screen.FontLibrary.hmi.yml` | Texts (per project language) and fonts; the screen refers to them (`Text: TextLibrary.Text_1`) |
| `<name>.screen.VirtualEventModule.hmi.js`, `<name>.screen.VirtualTriggerModule.hmi.js` | The scripts of its events and of its script dynamizations |

```yaml
          Level:
            ObjectType: HmiIOField
            Left: 20
            Top: 80
            Width: 120
            Height: 30
            Dynamics:
              ProcessValue:
                ObjectType: HmiTagDynamic
                Tag: Tank1_Level
                Property: ProcessValue
```

- The files hold the whole screen: what you leave out is removed or goes back to its default. On V21.1 a write replaces the screen, or is refused by TIA Portal and changes nothing. It takes 2 to 8 s per screen, plus a read before and after.
- A new item needs only its type, position and what differs from the default. The order of the items is their z-order.
- Copy a screen by copying its folder and giving the folder, the files, the name below `Screens:` and the `ScriptFile` entries the new name.
- When you remove an item, also remove its entry below `ValueConverters`.
- TIA Portal imports tags and property names that don't exist without an error; `write_source_tree` warns about them.
- Graphics are only referred to by name; the files themselves are not exported.
- A tree from an older TiaMcp has its screens as `.json` (classic WinCC: `.xml`). They become these files the next time they are read, or written: a file you edited can still be written. If you read before writing, your edited file is kept as `<name>.json.edited`.

### TIA Portal V21

V21 has no export or import for Unified screens, so TiaMcp makes the same files from the Openness object model and writes them back through it. V21.1 can import them as they are. What is different from V21.1:

- A write sends only what differs from the screen in the project, so it doesn't touch what the files lack. A new screen goes item by item: about a minute for a few hundred items. Failures are reported per property and the rest still applies.
- Openness V21 doesn't show groups, layers, fonts other than Arial, Siemens Sans, SimSun and Times New Roman (the files say Arial), which axis a trend uses, formulas, and the other languages of faceplate texts. These are not in the files and stay as they are in the project; the read notes what it can see is missing. Items in a group have coordinates relative to the group.
- The order of the items, layers and new items in a group can't be written; `write_source_tree` says so.

### Raw format (.json)

A screen can also be read as the Openness object model itself: `HMI screen 'Overview' [json]` gives `Screens/<group>/<name>.json`, which can be written too. Keys are the exact Openness property names; lower-case keys are reserved for items, dynamizations, events and the item name/type:

```json
{
  "name": "Overview", "Width": 1920, "Height": 1080,
  "items": [
    { "name": "Title", "type": "Text", "Left": 20, "Top": 10, "Width": 400, "Height": 40,
      "Text": "Overview", "Font": { "Size": 20 } },
    { "name": "Setpoint", "type": "IOField", "Left": 20, "Top": 80, "Width": 120, "Height": 30,
      "dynamizations": { "ProcessValue": "Tank1_Setpoint" } },
    { "name": "Start", "type": "Button", "Left": 160, "Top": 80, "Width": 100, "Height": 30,
      "Text": "Start", "events": { "Tapped": "Tags('Tank1_Start').Write(true);" } },
    { "name": "Motor_1", "type": "FaceplateContainer", "ContainedType": "V1.0.0\\FP_Motor", "Left": 300, "Top": 80,
      "Interface": { "Motor": "Motor_1", "Label": "M1" } }
  ]
}
```

- A read leaves out values still at their default. Defaults are sampled from a scratch screen inside a transaction that is rolled back, so the project is not changed.
- A write sets every key in the file; leaving a property, dynamization or event out doesn't reset it (set the default value, or `null` to remove a dynamization or script). Items are matched by name: new names are created, removed items are deleted. Failures are reported per property and the rest still applies.
- A new screen is created by adding a new `.json` file. Openness can't copy a Unified screen, so a copy is a new file too.
- Faceplates must be in the **project library**. `list_library_types` gives the `ContainedType` (`V<version>\<type>`), `read_faceplate_type` the interface. A UDT-typed interface property takes the HMI tag name as its value; texts are plain text. An interface property bound to a tag is an object, `{"type": "Tag", "Tag": "<HMI tag>"}`: a plain string is a static value.
- Writing is slow: every item goes through Openness separately, so creating, copying or force-writing a screen of a few hundred items takes about a minute. An edited screen only gets its changed properties written, by comparing the file with its copy as last read (`.base/` in the tree).
- `HmiSystemDiagnosisControl.ScriptDiagnosisOverviewText` and the `SystemDiagnosisControlScriptBlock` of its script columns are never read or written: reading them crashes TIA Portal V21.

## Classic WinCC screens

Screens, screen templates and pop-up screens of Comfort and Advanced panels have the same layout: a folder per screen with `<name>.screen.hmi.yml`, `<name>.screen.TextLibrary.hmi.yml` and `<name>.screen.FontLibrary.hmi.yml`. TIA Portal has no such format for them; TiaMcp converts its Openness XML, so the object, property and function names are classic's own:

```yaml
        ScreenItems:
          Start:
            ObjectType: Hmi.Screen.Button
            BackColor: 0xFF636571
            Left: 20
            Top: 80
            Events:
              Press:
                EventHandler:
                  FunctionListEntries:
                    SetTag:
                      Type: SystemFunction
                      Parameters:
                        Tag AS Link: Pump_Run
                        Value AS Double: 1
            TextOff: TextLibrary.Text_1
```

- The files hold the whole screen, without the values TIA Portal has as default: what you leave out is removed or goes back to its default.
- `AS Link` refers to another object by name (a tag, a screen, ...), `AS Ref: '@Screen'` to the screen itself, `AS Double`, `AS Int32`, `AS String`, ... say what type a value has.
- Copy a screen by copying its folder; give the folder, the files and the name below `Screens:` the new name, and the screen a free `Number`.
- Nothing is lost in the conversion: a screen that holds something the YAML can't express is read as `.xml`, with a note. Read `HMI screen 'Main' [xml]` to get the raw XML of any screen; that can be written too.
- What follows from other values is not in the files: the position and size of a line, polyline or polygon (move it by its `Points`), the radius of a circle or ellipse. A `.xml` in which these contradict each other is refused: it makes TIA Portal terminate itself.
- A screen with objects that Openness doesn't export (such as a trend or alarm view) can be read, but not overwritten; see [Known limitations](#known-limitations).
- TIA Portal numbers the `TabIndex` of a screen's objects again, without gaps, when it imports the screen.

## GRAPH (S7-GRAPH/SFC) blocks

GRAPH blocks read/write as a compact text DSL instead of raw graphical XML:

```
GRAPH_BLOCK "ExampleProcess_SFC"
INTERFACE
  VAR_INPUT ... END_VAR
END_INTERFACE
PREOPERATIONS ... END_PREOPERATIONS
SEQUENCE "Sequence1"
  STEP 100 "StepName" [INIT] MAX_TIME=T#10S WARN_TIME=T#9S
    ACTION S: #SomeOutput
    SUPERVISION: #cond1 AND NOT #cond2
    INTERLOCK: ...
  END_STEP
  TRANSITION 100 "Trans100": (#iq_Sensor.Status.InActive AND NOT #iq_NextStep.Enabled)
  BRANCHES ... END_BRANCHES
  CONNECTIONS
    STEP 100 -> TRANSITION 100
  END_CONNECTIONS
END_SEQUENCE
END_GRAPH_BLOCK
```

Only step/transition attributes, actions, and matched-by-number conditions are writable. Interface, `PREOPERATIONS`, `BRANCHES`, and `CONNECTIONS` (topology) are read-only in this version. GRAPH blocks must also be consistent (compiled) before they can be read or written at all — that's a Siemens API requirement, not a TiaMcp restriction.

A new `.graph.il` file in the source tree is created by cloning an existing GRAPH block of the PLC and reshaping it — Openness has no from-scratch GRAPH creation API.

## Fail-safe (F-) blocks

TIA Portal doesn't import F-blocks from `.s7dcl`, so an F-block is read with its `.xml` next to the `.s7dcl` and written from the `.xml` (a `.s7dcl` edit is refused). Log on to the safety program in TIA Portal first. Every F-block write compiles the PLC and reports the result. A failed F import leaves orphaned cross-references in the project that only closing it without saving removes; until then further block writes are refused (`tia_connect releaseFailedImportBlock=true` lifts this after a save). A new F-block can be created from its `.s7dcl`.

## Hardware configuration

TIA Portal V21.1 exports the hardware configuration as one YAML file: devices, modules, interfaces, ports, I/O addresses, parameters, subnets and IO systems. A full read puts it in `Devices & networks/Hardware.yml`; read only that with `items: ["hardware configuration"]`. It isn't there on V21.

`write_source_tree` sets the values that were edited, all of them or, when one fails, none:

| Change | Where in the file |
|---|---|
| Parameter | A line below `Parameters:` |
| IP address and subnet mask | `Address: '192.168.0.1/24'` |
| PROFINET device name | `ProfinetDeviceName` in a `- Type: 'Profinet'` entry below `Addresses:`. Without that entry, TIA Portal generates the name |
| I/O address | `InputAddress`, `OutputAddress`. PLC tags don't move along: change their addresses too |

Adding, removing and renaming devices and modules, their type and slot, and network connections are refused: do those in TIA Portal. TIA Portal does have an import for this file, but only into an empty project. Compile the hardware in TIA Portal after a write: TIA Portal takes some wrong values through Openness without an error, such as a PROFINET device number that is used twice. The `compile` tool compiles software only.

TIA Portal leaves out every device with a module its export doesn't support, as a whole. In V21.1 that goes for S7-1200 up to firmware V4, F-, R/H- and HF-CPUs, communication and technology modules of the S7-1500, HMI panels, PC stations, SCALANCE, SINAMICS (other than by GSD file) and ET 200S, pro, AL and eco. `read_source_tree` says how many; `Hardware.skipped.txt` lists them with the modules that cause it.

## Source tree

`read_source_tree` exports PLC blocks, tag tables, UDTs, alarm text lists, watch tables and the force table, WinCC Unified HMI tag tables, text lists, screens, global script modules and alarms, and classic WinCC screens, screen templates, pop-up screens, tag tables, VB scripts and text lists to disk, in folders mirroring the TIA Portal project tree — the whole project, or only the items, groups or sections (`Screens`, `HMI tags`) you name:

```
<targetDirectory>/
  <PlcName>/                                      (as the project tree shows it, see below)
    Program blocks/<group path>/
      Main.s7dcl
      Main.s7res
    PLC tags/<group path>/
      Default tag table.csv
    PLC data types/<group path>/
      SomeUdt.s7dcl
    PLC alarm text lists/
      Textlist_ErrorsMessages.csv
    Watch and force tables/<group path>/
      Conveyor checks.csv
      Force table.csv                             (read-only)
  <HmiName>/
    HMI tags/<group path>/
      Default tag table.csv/xml                   (Unified/classic)
    HMI alarms/                                   (Unified only)
      DiscreteAlarms.csv
      AnalogAlarms.csv
      AlarmClasses.csv
    Scripts/                                      (Unified global modules; read-only)
      GlobalModule.js
    VB scripts/<folder path>/                     (classic only)
      SomeScript.vbs/xml
    Screens/<group path>/
      Overview/Overview.screen.hmi.yml, ...
      Overview.json/xml                           (raw: Unified/classic)
    Screen templates/<group path>/                (classic only)
      Template/Template.screen.hmi.yml, ...
    Pop-up screens/<group path>/                  (classic only)
      Popup/Popup.screen.hmi.yml, ...
    Text lists/
      States.csv/xml                              (Unified/classic)
  Devices & networks/                             (TIA Portal V21.1 and later)
    Hardware.yml
    Hardware.tia.lock.json                        (read-only)
    Hardware.skipped.txt                          (read-only)
  _export_summary.txt
  _manifest.json
  _progress.log                                   (what the last read or write did, live)
  .base/                                          (.json screens and Hardware.yml as last read)
```

Each PLC and HMI is named as TIA Portal's project tree shows it: a PLC by its CPU (the S7 station above it isn't shown), an HMI on a PC station or panel by that station (`PC_1`, not its `HMI_RT_1`). A station holding more than one software (an HMI and a software PLC) keeps the software names. These names are the folders and the `=== ... ===` headers; every tool also accepts the software's own name. A tree read by an older TiaMcp has its folders moved to the new names on the next read or write. `project_status` lists both names per software.

WinCC Unified global script modules are exported as `Scripts/<module>.js`. They are read-only: `write_source_tree` refuses an edited or new module. Create, change or delete modules in TIA Portal, then read them again.

A `/` in a group name gives a folder per part (`Valve fwd / rev` → `Valve fwd/ rev/`), and folder names lose trailing spaces and dots, as Windows does. A new file in such a folder goes to the group read into it; the group tools take the name as it is (`groupPath: "Valve fwd / rev/Sub"`).

Read and edit the files with your own file tools, then call `write_source_tree`. It writes back only what changed since the read — edited files, plus new files as new blocks, UDTs, tag tables, watch tables or Unified screens — in dependency order, and then reads the written items back so the files show what TIA Portal made of them. Removing a row from a tag table or HMI alarm CSV deletes that tag or alarm (a dry run names what it would delete); deleting a file does not delete the item (use the `delete_*` tools). An item whose write failed halfway keeps your edit in its file; fix the cause and write it again. A WinCC Unified tag table bound to a connection the HMI doesn't have is refused as a whole, naming the connections it does have. HMI alarm texts are plain text in the editing language only. Alarm texts that older versions wrapped in `<body><p>` again on every write are read back repaired; the next write fixes them in the project.

WinCC Unified HMI tag tables leave out the length of String/WString tags by default, because reading it costs an Openness call per tag. Read with `hmiTagLength: true` to get a `Length` column; the tree remembers the setting. Only internal tags take a written length; a PLC-bound tag has its PLC tag's.

An open HMI tag editor in TIA Portal (e.g. "Show all tags") slows every Openness call on that HMI down, a read or write of its tag tables about eight times. Close it while working through TiaMcp.

PLC alarm text lists: one CSV per user list (`From`, `To`, one `Text [language]` column per project language). TIA Portal's Excel import replaces whole lists, so a write starts from a fresh export, changes only the lists being written and imports that; removing a row deletes that entry (not when writing a tree read from another project). Lists can't be created through Openness - create a new list in TIA Portal first. System lists (`SYSTEM_*`) are not exported.

PLC watch tables: one CSV per table in `Watch and force tables/<group path>/`, rows in table order: `Name` (symbol or `%` address as typed in TIA Portal; an address that has a tag reads back as that tag), `DisplayFormat` (empty: TIA Portal picks one by data type), `ModifyValue`, `MonitorTrigger` and `ModifyTrigger` (empty: `Permanent`), and one `Comment [language]` column per language. A comment row has `//` as `Name` and its text in the comment columns (`// text` in `Name` also works, for the first language); a blank row is all empty. The modify checkbox isn't in the export and Openness can't set it: a write replaces the table with every box unticked, so tick it in TIA Portal afterward. A write replaces the whole table (or creates it, and its group): TIA Portal must first resolve every row - the write imports the rows without display formats into a scratch table (`TiaMcp_check_...`, deleted right after) and, if that table is inconsistent, narrows it down to the rows it can't resolve; then nothing is written and those rows are listed. A dry run skips that check. TIA Portal refuses to export a table it reports inconsistent: one with a row that doesn't resolve, but also a valid one that hasn't been opened since the project was. Open the table in TIA Portal and read again, or read with `openWatchTables: true`, which opens such tables itself (the editor tabs stay open and the project may show unsaved changes). Writing a table that can't be exported for the change check is refused without `force`. The force table (`ForceValue` instead of `ModifyValue`, no `ModifyTrigger`) is read-only.

WinCC Unified text lists: one CSV per list in `Text lists/`, with the same columns as a PLC alarm text list (`From`, `To`, one `Text [language]` column per project language); the list's default entry (the text for every value no other row has) is the row with `From` = `Default` and an empty `To`. Openness only reads and writes all lists of an HMI at once (as TIA Portal's YAML export), so a write starts from a fresh export, changes only the lists being written, imports that and checks what TIA Portal made of it; removing a row deletes that entry (not when writing a tree read from another project). A new CSV creates a list, but only next to an existing one: create the HMI's first list in TIA Portal. Show a list on a screen with a SymbolicIOField's `"ResourceList": "<list>"`. System text lists are not exported.

Classic WinCC screens, templates and pop-ups are YAML files (see [Classic WinCC screens](#classic-wincc-screens)); tag tables and text lists are native Openness XML (the `DocumentInfo` block is left out so an unchanged object reads back identically). They are written in dependency order (text lists, tag tables, VB scripts, templates and pop-ups, screens); a screen whose `Number` is already used by another screen is refused before the import, since TIA Portal V21 terminates itself on that; so is an object whose name is already used in another folder. A VB script is read as `.vbs`, its code only; writing it patches the code into a fresh export, so name, Sub/Function type and parameters stay as they are. A new script needs its `.xml` (copy a similar script's and rename it); edit the `.xml` to change the parameters. Graphic lists are not exported: exporting one crashed TIA Portal V21 (`InvalidCastException` in `UpdateOpenLinks`); a full read reports them as SKIPPED.

`_manifest.json` (version 2; an older version 1 manifest is still read) records what each item looked like when it was read, and in which formats. An item that was changed in TIA Portal since then is refused rather than overwritten (`force` overrides this). To write only a few items, pass `itemList` with the tree; a folder holding just some files in the same layout (no `_manifest.json`) is also written, but without these checks.

In a Multiuser local session, `read_source_tree` also records each item's mark state: marked by me, marked by another user, or not up to date with the server (shown in `_export_summary.txt` and the read result). It costs an Openness call per object, about 35 ms per block, UDT or screen and per tag or alarm of a table: roughly a minute for a project of a few hundred blocks and a thousand tags. `write_source_tree` checks the items it writes again and refuses those marked by another user or not up to date (`force` overrides this). Openness can't refresh a local session: refresh it in the TIA Portal GUI, then read again. A tree read from one project can also be written in full into another, e.g. to restore it into an empty PLC.

### Progress and cancelling

A read or write that takes longer than 1.5 s opens a small window at the bottom right of the primary screen: phase, item, a bar per kind (`export - PLC_1: block`, `37 of 120`) and the elapsed time, with a **Cancel** button. It is on by default; to turn it off, add `"env": { "TIAMCP_PROGRESS_WINDOW": "0" }` to the server in `.mcp.json`. The same progress goes to `_progress.log` in the tree (follow it with `Get-Content _progress.log -Wait`) and as MCP progress notifications; the result ends with the time per phase.

Cancel stops a read during its export, and a write before it changes anything: nothing is changed. During a write it finishes the current item, reports the rest SKIPPED and reads back what it wrote.

## License

AGPL-3.0 (see [LICENSE](LICENSE)). Contributions require signing the [CLA](CLA.md) — see [CONTRIBUTING.md](CONTRIBUTING.md).

## Not (yet) supported

- Hardware configuration on TIA Portal V21; on V21.1, adding and removing devices and modules (see [Hardware configuration](#hardware-configuration)).
- Explicit block numbering (manual vs. automatic, specific number).

## Known limitations

- A block with STL embedded in a mixed FBD/LAD/SCL block can only be written through its raw `.xml`; whole-block STL is fully supported (see the STL section above). To drop the STL through the `.s7dcl`, remove its placeholder networks and delete the block's `.stl-networks` file; a tree that holds neither is not recognized as having STL.
- TIA Portal V21's `.s7dcl` import gets some blocks wrong without an error. `read_source_tree` warns about each one (`WARNING` line), and `write_source_tree` refuses to write such a `.s7dcl`; the message gives the workaround (often: write the block's `.xml` instead):
  - an array access inside an index in a LAD/FBD network (`"DB_A".arr["DB_B".structArr[1].idx]`) is mangled into one quoted name;
  - a project FB or UDT named like a system type (`TON`, `TOF`, `TP`, `TONR`, `CTU`, `CTD`, `CTUD`, `R_TRIG`, `F_TRIG`) is replaced by the system type;
  - an AT overlay becomes an independent variable (`.s7dcl` has no AT; the read marks the overlay's line with a `// TiaMcp: AT` comment).
- TIA Portal V21 terminates when it overwrites a block with a textual interface (`S7_EditorMode := "[SCL,TextualInterface]"`) that was exported more than once since the project was opened or the block was last written. `write_source_tree` counts the exports and refuses such a write; save, close and reopen the project (`tia_connect` with `projectPath`) and write right away. After attaching to an already open project the count is unknown, so these writes are refused until the project is reopened through TiaMcp.
- WinCC Unified screen-item groups are not in Openness V21: a grouped item reads as an ordinary item of the screen, with its position (`Left`/`Top`, `Points`, `CenterX`/`CenterY`) relative to the group, whose own position can't be read. Several grouped shapes can therefore read back at the same spot near 0,0. A write that doesn't change their position leaves them where they are; check the layout around grouped graphics in TIA Portal, or ungroup them there.
- GRAPH blocks can only be created by cloning an existing one (see the GRAPH section above), not from scratch.
- A write doesn't make the instance DB of a new FB: add its `.s7dcl` to the tree or call `create_plc_instance_db`. The write result names called blocks that don't exist.
- Openness leaves some objects out of the export of a classic WinCC screen without an error, such as trend and alarm views, and an import would delete them. `read_source_tree` notes such a screen, and `write_source_tree` refuses to overwrite it, as YAML and as `.xml`; change it in TIA Portal. TiaMcp sees it by a gap in the tab order, so it misses a left-out object that is the last in the tab order or not in it. The compiler doesn't report the loss. After writing a screen that has such a view, check it in TIA Portal before you save the project.
- Classic WinCC (Comfort/Advanced/RT Advanced): alarms are not reachable through Openness; graphic lists are skipped (export crashes TIA Portal V21); objects can't be renamed or deleted through TiaMcp yet.
- PLC alarm text lists: only existing user lists can be written; the screen-number check for classic screens exports every screen once per write (about a minute for ~50 screens).
