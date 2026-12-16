# Implementation status

Implementation status per object type. **List** = enumerate all objects of that type; **Read/Update** = the object's content, through the source tree; **Rename/Delete** = the object itself.

✅ supported · ⚠️ partial (see notes) · ❌ not supported · — not applicable

Runs on TIA Portal V21 and V21.1 (see README, TIA Portal version). For object types TiaMcp doesn't support yet, the notes say what the Openness API (TIA Portal V21) offers for them.

## PLC

| Object | List | Create | Read | Update | Rename | Delete | Notes |
|---|---|---|---|---|---|---|---|
| Block: SCL / FBD / LAD / global DB | ✅ | ✅ | ✅ | ⚠️ | ✅ | ✅ | `.s7dcl` / `.s7res`, or `.xml` (every block). A `.s7dcl` the import would get wrong (nested index in LAD/FBD, project type named like a system type, AT overlay) is refused; so is overwriting a textual-interface block exported more than once since the project was opened (TIA Portal terminates) - see README, Known limitations |
| Block: GRAPH | ✅ | ⚠️ | ✅ | ⚠️ | ✅ | ✅ | `.graph.il`; create clones an existing GRAPH block as template; topology editing is limited |
| Block: STL (whole block) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | `.awl` |
| Block: embedded STL networks | ✅ | ⚠️ | ✅ | ⚠️ | ✅ | ✅ | Read-only sidecar (`.stl-networks.awl`); the block is writable through its `.xml` only; rename/delete act on the whole block |
| Block: fail-safe (F_FBD, F_LAD, F-DB) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | Written from `.xml` (read by default next to the `.s7dcl`); needs the safety login. Compiles after each write; a failed F import blocks further block writes in that project state |
| Instance-DB | ✅ | ✅ | ✅ | ❌ | ✅ | ✅ | Created from its `.s7dcl` or bound to an FB; read adds the resolved member list (`.interface.txt`) |
| Block number | ✅ | — | ✅ | ✅ | — | — | Shown by `list_project` and `_export_summary.txt` (`FB44`); changed with `renumber_plc_blocks` (fixed or automatic, many blocks per call), not through the files |
| Block group | ⚠️ | ✅ | — | — | ✅ | ✅ | Only visible through the group paths of the blocks in it; empty groups are not listed |
| UDT (PLC data type) | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | `.s7dcl` / `.s7res`, or `.xml` |
| UDT group | ⚠️ | ✅ | — | — | ✅ | ✅ | Empty groups are not listed |
| Tag table | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | `.csv`, or `.xml` (replaces the whole table) |
| Tag | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | Through the tag table CSV (a removed row deletes the tag); rename via `rename_plc_tag` (keeps references) |
| Tag table group | ✅ | ✅ | — | — | ✅ | ✅ | Empty groups are listed as `Group/` |
| User constant | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete, import/export |
| Watch table | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | `.csv` (rows, comment rows, display format, modify value, triggers, comments per language), or `.xml`; a write replaces the whole table after TIA Portal resolved every row (unresolved rows are listed, nothing written). The modify checkbox can't be set through Openness. A table TIA Portal reports inconsistent can't be read; opening it in the editor can fix that (`openWatchTables`) |
| Watch/force table group | ✅ | ✅ | — | — | ✅ | ✅ | Empty groups are listed; created by a write into a new folder too |
| Force table | ✅ | — | ✅ | ❌ | — | — | Read-only `.csv` / `.xml` (Openness can import it, but writing it would set up forcing) |
| External source (`.scl` / `.awl` / `.db`) | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create from file, delete, generate blocks from a source |
| External source group | ❌ | ❌ | — | — | ❌ | ❌ | Openness: create, delete |
| Technology object (PID, motion, counter) | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete, import/export |
| Technology object group | ❌ | ❌ | — | — | ❌ | ❌ | Openness: create, delete |
| PLC alarm text list | ✅ | ❌ | ✅ | ✅ | ❌ | ❌ | User lists as `.csv` (one per list) through the source tree; written by patching a fresh Excel export (a removed row deletes the entry). Openness: create, delete |
| PLC alarm class | ❌ | — | ❌ | ❌ | — | — | Openness: import/export only |
| Supervision (ProDiag) settings | — | — | ❌ | ❌ | — | — | Openness: import/export only |
| Software unit (S7-1500) + relations | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete |
| OPC UA server interface / reference namespace | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete, import/export |

## HMI (WinCC Unified)

| Object | List | Create | Read | Update | Rename | Delete | Notes |
|---|---|---|---|---|---|---|---|
| HMI tag table | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | `.csv` |
| HMI tag | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | Through the tag table CSV (a removed row deletes the tag); rename via `rename_hmi_tag` (keeps alarm references). The Connection must exist in the HMI |
| HMI tag table group | ✅ | ✅ | — | — | ✅ | ✅ | Empty groups are listed as `Group/` |
| Alarm class | ✅ | ✅ | ✅ | ✅ | ❌ | ✅ | `AlarmClasses.csv` |
| Alarm (discrete / analog) | ✅ | ✅ | ✅ | ✅ | ❌ | ✅ | `DiscreteAlarms.csv` / `AnalogAlarms.csv` (a removed row deletes the alarm). Texts in the editing language only |
| Screen | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | `.screen.hmi.yml` with its text, font and script files. V21.1: native Openness export. V21 has none: made from and written to the object model, without groups, layers and some fonts (see README). Raw: `.json` |
| Screen item (incl. faceplate) | ✅ | ✅ | ✅ | ✅ | ❌ | ✅ | Through the screen files: properties, dynamizations, events, faceplate interface. Z-order only on V21.1 (the order in the file) |
| Screen group | ✅ | ✅ | — | — | ✅ | ✅ | Empty groups are listed as `Group/` |
| Script module (global) | ✅ | ❌ | ✅ | ❌ | ❌ | ❌ | `Scripts/<module>.js`, native Openness export; read-only |
| Text list | ✅ | ✅ | ✅ | ✅ | ❌ | ✅ | `.csv` per list, the columns of a PLC alarm text list (the default entry is a `Default` row); written by patching a fresh YAML export of all lists (a removed row deletes the entry). The HMI needs one list made in TIA Portal before others can be created. Openness has no rename |
| Graphic list | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: delete, import/export |
| HMI connection | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Only checked when writing tags. Openness: create, delete |
| Data log / alarm log / logging tag | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete |

## HMI (classic WinCC: Comfort / Advanced / RT Advanced)

| Object | List | Create | Read | Update | Rename | Delete | Notes |
|---|---|---|---|---|---|---|---|
| Screen | ✅ | ✅ | ✅ | ✅ | ❌ | ❌ | `.screen.hmi.yml` with its text and font files, converted from the Openness XML; raw `.xml`. Duplicate screen numbers refused before import (TIA Portal V21 terminates itself); so is overwriting a screen with objects Openness doesn't export (trend or alarm view, ...) - see README, Known limitations |
| Screen template / pop-up screen | ✅ | ✅ | ✅ | ✅ | ❌ | ❌ | As a screen |
| Screen / template / pop-up folder | ⚠️ | ✅ | — | — | ❌ | ❌ | Folders follow the tree; created on write; empty folders not listed |
| HMI tag table | ✅ | ✅ | ✅ | ✅ | ❌ | ❌ | `.xml` |
| Text list | ✅ | ✅ | ✅ | ✅ | ❌ | ❌ | `.xml` |
| VB script (+ folder) | ✅ | ✅ | ✅ | ✅ | ❌ | ❌ | `.vbs` (code only, patched into a fresh export on write) or `.xml`; create from `.xml` only |
| Graphic list | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Export crashes TIA Portal V21; skipped with a note |
| Alarms | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Not in the classic Openness object model |

## Project

| Object | List | Create | Read | Update | Rename | Delete | Notes |
|---|---|---|---|---|---|---|---|
| TIA Portal instance | ✅ | ✅ | — | — | — | — | Create: start the GUI (`tia_connect` `startPortal`) |
| Project | — | ❌ | ✅ | ✅ | ❌ | ❌ | Open/close, status, save, save as. Saving a project from an older TIA Portal version (V21 in V21.1) needs `save_project` `saveAsNewVersion`. Protected projects (user management) can't be opened through Openness yet |
| Multiuser local session | — | ❌ | ✅ | ❌ | — | — | Open with `tia_connect`; `project_status` tells whether the server has newer changes and lists marked objects. The source tree records each item's mark state and refuses writing items marked by others or not up to date. Refresh: not in Openness (use the GUI); commit: not exposed yet |
| Source tree | — | — | ✅ | ✅ | — | — | All source is read and written through it; partial reads; writes back only changes, refuses items changed in TIA Portal since the read; never deletes items. Progress window with a Cancel button, `_progress.log` and MCP progress notifications; time per phase in the result |

## Hardware & library

| Object | List | Create | Read | Update | Rename | Delete | Notes |
|---|---|---|---|---|---|---|---|
| Hardware configuration (TIA Portal V21.1+) | ✅ | — | ⚠️ | ⚠️ | — | — | `Hardware.yml`, one file per project with the devices, modules, subnets and IO systems below. Read: without the devices TIA Portal's export doesn't support. Update: parameters, IP addresses, PROFINET names and I/O addresses |
| Device + device group | ⚠️ | ❌ | ❌ | ❌ | ❌ | ❌ | `list_project` lists the PLC and HMI software. Openness: create, delete |
| Device item (module) | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create (plug), delete; attributes via properties |
| Subnet / IO system | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete, connect nodes |
| Sync domain / MRP domain | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete |
| Web server / OPC UA user | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete |
| Library master copy + folder | ❌ | ❌ | ❌ | ❌ | ❌ | ❌ | Openness: create, delete |
| Library type + version + folder | ⚠️ | ❌ | ⚠️ | ❌ | ❌ | ❌ | Project library only: `list_library_types`, faceplate interface via `read_faceplate_type`. Openness: create from blocks/UDTs, delete, export |
