# ModPackages injection research

## Outcome

The shipped Rising Storm 2 `VNEditor.exe` has no supported command-line option
that accepts `ModPackages=AircraftMod` as a scalar value. It reads the package
array from the active editor INI in several independent places.

There are two practical directions:

1. `EDITORINI=` or `MODINI` can select a different file. This does not satisfy the
   requirement to avoid an INI payload, and `MODINI` uses a fixed relative path.
2. A hash-guarded process-time patch can replace the in-memory
   `TArray<FString>` after the config read and before `UMakeCommandlet` copies it.
   This avoids both user-config edits and temporary INI files. The exact hook
   points below are for the VNEditor hash recorded in this document.

The second direction is the recommended prototype. A two-hook `-full` proof of
concept has now been dynamically verified against the shipping executable. It
started VNEditor suspended, substituted an injected `AircraftMod` string, and
restored the original array after Unreal copied the package list. The normal
compiler then saved `AircraftMod.u`. The next step is to move the proof into
the supported C# wrapper and add the stale-check/editor-init coverage required
for incremental builds.

This is research, not a production patch recipe. No patched executable is
checked into the repository.

Implementation-oriented readers should continue with the
[C# implementation appendix](appendices/MODPACKAGES_CSHARP_IMPLEMENTATION_APPENDIX.md).
It specifies the manifest, wrapper integration point, UE3 payload ABI, native
calls, instruction replay, rollback order, and acceptance tests. The appendix
links to self-contained C# reference files for the P/Invokes and injector.

## Experiment ledger

| ID | Attempt | Result | Why |
|---|---|---|---|
| S1 | Search all available UDK/VNEditor images for package-related strings and command-line switches | Found `EDITORINI=`, `DEFEDITORINI=`, and RS2-specific `MODINI`, but no direct package-value switch | The commandlet's package input is an array obtained from `FConfigCacheIni`, not from `UCommandlet::ParseCommandLine` |
| D1 | Run `make` with `-EDITORINI=<path containing spaces>` and a temporary 239-byte config | The command line was logged, but the mod was not compiled | The old parser/file path handling did not produce a usable active editor config |
| D2 | Repeat with a quote-free absolute path and a minimal config | The path was definitely parsed; VNEditor expanded the file from 239 bytes to about 42 KB, removed the custom package entry, and compiled only the normal `EditPackages` | Startup treats a user editor INI as a generated/upgradeable config and called `appCheckIniForOutdatedness`; the probe lacked matching version state |
| D3 | Put a complete, versioned editor config in an NTFS alternate stream on `VNEditor.exe`; use `-EDITORINI=Binaries\Win64\VNEditor.exe:AircraftModBuild.ini` | VNEditor completed `make` with zero compiler errors, but did not compile `AircraftMod` | The UE3 config/file-manager path did not successfully read the ADS as the selected editor INI; fallback/default package data remained active |
| G1 | Trace the PDB-bearing UDK `UMakeCommandlet::Main`, editor Init, and stale-check paths | Identified all three independent reads of `ModPackages` and their exact C++ operations | PDB names and decompilation exposed `GetArray`, `GetSectionPrivate`, and `MultiFind` calls |
| G2 | Trace the shipping VNEditor functions and xrefs | Mapped the same operations into shipping code and identified `RVA 0x10395cd/0x10395d2/0x10398e2` in `UMakeCommandlet` | The shipping byte sequence matched the symbol-rich control/data flow |
| X1 | Launch VNEditor through the x64dbg MCP loader with command-line arguments | The PEB showed that the MCP loader dropped the requested argv | Tool launch behavior, not VNEditor behavior |
| X2 | At the `appInit` entry breakpoint, replace `RCX` with an injected UTF-16 command line containing `make -useunpublished -full -FORCELOGFLUSH -log` | VNEditor logged the injected command line exactly, including `-log` | Startup copies the command-line pointer argument passed in `RCX` before commandlet dispatch |
| X3 | Attempt to stop after the config-array read in UMake under x64dbg | Not completed end-to-end in the bounded debugger run | The debugger-instrumented process stalled before the commandlet log point, so x64dbg was not suitable for array-replacement validation |
| R1 | Start VNEditor suspended from a native process harness, validate both 16-byte signatures, install two rel32 trampolines, inject `AircraftMod`, and run `-full -log` | Worked. The log compiled and saved only `AircraftMod`, not `VNBR`; 4041 lines/404 statements compiled with 0 errors and 4 warnings, then VNEditor exited cleanly | The first hook replaced `[RBP+0x30]` for the exact copy loop, and the second restored Unreal's original array before cleanup |

The `-log` switch was added to every VNEditor research run after the explicit
request for it. The final command-line test above is useful independent
evidence that the startup command line can be injected in memory: the editor
itself logged the exact intended arguments.

## Research procedure and evidence

### 1. Static identification in the PDB build

The search started with the literal `ModPackages` because a direct command
line implementation would need to reference either that section name, the key
name, or a new switch string. The PDB-bearing game UDK build supplied the
source-level function structure:

```text
UMakeCommandlet::Main
  FConfigCacheIni::GetArray(
      GConfig, "ModPackages", "ModPackages", &ModPackages, GEditorIni)

UEditorEngine::Init
  FConfigCacheIni::GetSectionPrivate(
      GConfig, "ModPackages", ..., GEditorIni)
  TMultiMap::MultiFind("ModPackages", &ModPackages)

AreScriptPackagesOutOfDate
  FConfigCacheIni::GetSectionPrivate(...)
  TMultiMap::MultiFind("ModPackages", &ModPackages)
```

This immediately ruled out patching the compiler itself. Package selection is
resolved before source parsing and `CompileScripts`; by the time `MakeScripts`
and `CompileScripts` execute, the package list is already an Unreal-owned
string array.

`FConfigCacheIni::SetArray` was also found at PDB VA `0x140020a70`. It can
modify the in-memory configuration cache, but it removes/creates multimap keys
and sets `FConfigFile::Dirty = 1`. Using it without a dirty-state/flush
strategy would risk writing the injected package list back to the user's
config. That is why the transient read-and-restore patch is safer for the
first prototype.

### 2. Mapping the PDB behavior into shipping VNEditor

The shipping executable lacks the PDB function names, so xrefs were followed
from the string literals:

| String VA | Shipping xref | Mapped role |
|---:|---:|---|
| `0x142849978` | `0x14102c335` | stale-check `GetSectionPrivate` section |
| `0x142849ac0` | `0x14102c35d` | stale-check `MultiFind` key |
| `0x14284b530` | `0x1410395b8` | commandlet `GetArray` key |
| `0x14284b548` | `0x1410395bf` | commandlet `GetArray` section |

The commandlet call at `0x1410395cd` then matches the five-argument Windows x64
ABI used by the PDB function:

```text
RCX = GConfig
RDX = "ModPackages" section
R8  = "ModPackages" key
R9  = output TArray<FString> at [RBP+0x30]
[RSP+0x20] = selected INI path
```

After the call, the original code does not immediately compile. It first
iterates `[RBP+0x30]`, allocates/copies each `FString`, and appends it to a
combined package list. That copy loop is what makes a short-lived substitution
possible.

### 3. Dynamic alternate-INI test

The first temporary test used:

```text
make -EDITORINI=<absolute path> -useunpublished -full -FORCELOGFLUSH -log
```

Static code proved that `EDITORINI=` writes the active `GEditorIni` global.
However, merely supplying a valid parser token was not enough:

1. A path containing spaces came through Windows command-line quoting in a form
   that did not produce a usable editor config for this legacy parser.
2. A quote-free path outside the game tree was parsed, as shown by the exact
   command line in `Launch.log`.
3. The minimal file's `[Configuration]`/`[ModPackages]` payload was not
   treated as authoritative user configuration.
4. VNEditor invoked `appCheckIniForOutdatedness`, regenerated the file from the
   active/default editor config, and removed the extra array value.

This is why a production file-based workaround would have to generate or copy
a full versioned user INI rather than a small three-section overlay. That still
does not meet the no-temporary-config requirement.

### 4. Dynamic alternate-stream test

The second dynamic test attempted to keep all payload data attached to the
editor image rather than create another directory entry:

```powershell
$streamPath = $editorPath + ':AircraftModBuild.ini'
[IO.File]::WriteAllText($streamPath, $completeEditorIni)
```

The process command line contained the same `-log` and:

```text
-EDITORINI=Binaries\Win64\VNEditor.exe:AircraftModBuild.ini
```

The commandlet executed and compiled the normal engine/editor package list.
It did not emit an `AircraftMod` heading, did not save an `AircraftMod.u`, and
returned success for that unrelated package set. Therefore the stream was not
an active input to the UE3 config cache. The stream was removed after the
process exited.

The likely technical boundary is UE3's `FFileManager`/config layering, which
performs existence, timestamp, hierarchy, and read operations that are not
equivalent to a regular file stream. The code did not provide enough
observable failure detail to distinguish the exact rejected operation, so
the result is recorded as "ADS path not viable" rather than a more specific
claim.

### 5. x64dbg command-line injection and its limitation

`VNEditor.exe`'s startup function receives the raw command-line string through
`RCX`. The x64dbg MCP `LoadBinary` operation did not preserve its documented
arguments in this environment; `GetPEB` showed only the executable path.

At the preexisting breakpoint on `FUN_1400b6b10`:

1. 256 bytes were allocated in the child.
2. `make -useunpublished -full -FORCELOGFLUSH -log` was written as UTF-16LE.
3. `RCX` was replaced with that allocation's address.
4. Execution resumed.
5. `Launch.log` recorded the exact injected command line.

This proved that the editor command line can be replaced at process startup,
but command-line injection alone still cannot express an array package
selection. Later package-array breakpoints did not produce a usable pause in
the bounded debugger session; the debugger-instrumented process reached system
initialization and then stalled before the `MakeCommandlet` log point.

The next validation should therefore run the hook from the C# wrapper's
suspended process path, without a GUI debugger attached. A remote trampoline
or Windows debug-event shim can supply equivalent observation without the
observed debugger startup behavior.

That follow-up was performed as R1. The direct suspended-process harness did
not use x64dbg.

### 6. Direct suspended-process trampoline test

The R1 test used a temporary in-memory C# harness and did not create a config
file or patch the executable on disk. The exact editor arguments were:

```text
make -useunpublished -full -FORCELOGFLUSH -log
```

Before calling `ResumeThread`, the harness:

1. called `CreateProcessW(..., CREATE_SUSPENDED, ...)`;
2. used `NtQueryInformationProcess` to obtain the PEB;
3. read the x64 PEB `ImageBaseAddress` at `PEB+0x10`;
4. resolved `module base + RVA 0x10395d2` and
   `module base + RVA 0x10398e2`;
5. compared all 16 guard bytes at each address;
6. allocated remote payload/stub pages with `VirtualAllocEx`;
7. wrote this one-element logical config array:

```text
TArray<FString>
    Data       = remote address of one FString descriptor
    ArrayNum   = 1
    ArrayMax   = 1

FString[0]
    Data       = remote address of "AircraftMod\0" in UTF-16LE
    ArrayNum   = 12
    ArrayMax   = 12
```

8. protected the two five-byte hook locations, wrote rel32 `JMP`
   instructions, restored each page's original protection, and resumed.

The first remote trampoline:

1. saved the original `[RBP+0x30]` 16-byte `TArray` descriptor;
2. copied in the injected descriptor;
3. reproduced the three instructions overwritten/straddled by the five-byte
   jump;
4. jumped to the first instruction after the originals at
   `module base + RVA 0x10395dd`.

The second trampoline:

1. restored the saved 16-byte original descriptor at `[RBP+0x30]`;
2. reproduced the two original instructions at the end of the mod-copy loop;
3. jumped to `module base + RVA 0x10398ec`.

`Launch.log` then showed, in order, the normal engine/editor package list and:

```text
--------------------AircraftMod - Release--------------------
PackageName = AircraftMod, LastPackagename = WebAdmin
Success: Compiled 4041 line(s), 404 statement(s).
Scripts successfully compiled - saving package ...\AircraftMod.u
Success - 0 error(s), 4 warning(s)
```

There was no `VNBR` heading or `VNBR.u` save in that run, even though the
research machine's ordinary `ROEditor.ini` contains both `AircraftMod` and
`VNBR`. The resulting `AircraftMod.u` was 283,952 bytes, and VNEditor logged a
normal object-subsystem shutdown. Its executable SHA-256 was still
`53C7BCAB5765F780443E7503AAFD7E34FA53429FD19B76B066B3397A7CE40D5C`, with no
alternate streams.

This proves:

- the post-read stack location is correct;
- the copy loop accepts a wrapper-owned UTF-16 package array;
- the target can be changed without changing PE bytes or an INI;
- restoring the array before cleanup avoids crossing Unreal's allocator
  boundary;
- the normal UnrealScript compiler and package saver execute unchanged.

It does not yet prove incremental or zero-autoload behavior. The proof used
`-full`, and `UEditorEngine::Init` had already run under the user's ordinary
config. The parent harness also reported a `WaitForSingleObject` timeout even
though `Launch.log` showed a complete exit and no `VNEditor.exe` process
remained. That is a defect in the temporary wait/probe harness, not evidence
of a VNEditor hang; production code should use the existing C# wrapper's
`WaitForExitAsync` path.

## Inspected binaries

| Binary | Evidence |
|---|---|
| `Rising Storm 2/Binaries/Win64/VNEditor.exe` | Shipping target; no PDB, direct bytes and disassembly inspected |
| `AircraftModResearch/UDK.exe` | PDB-bearing game UDK build; exact C++ symbols and decompilation |
| `AircraftModResearch/UDK/UDK.exe` | Stock UDK 2015 comparison |
| `AircraftModResearch/DebugDepots/Client/VNGame.exe` | PDB-bearing game reference for shared engine behavior |

The shipping VNEditor under test has:

| Property | Value |
|---|---|
| SHA-256 | `53C7BCAB5765F780443E7503AAFD7E34FA53429FD19B76B066B3397A7CE40D5C` |
| Length | 57,972,224 bytes |
| Preferred image base | `0x140000000` |
| PE | x64 PE32+ |

All virtual addresses and RVAs below must be revalidated after an editor
update. Runtime code must resolve each address as `module base + RVA` rather
than use the preferred image address directly.

## Where package selection is consumed

The PDB-bearing UDK build exposes the complete C++ path:

- `UMakeCommandlet::Main` at `0x140cf0700` reads:
  - `[UnrealEd.EditorEngine] EditPackages` from `GEngineIni`;
  - `[ModPackages] ModPackagesInPath` from `GEditorIni`;
  - `[ModPackages] ModOutputDir` from `GEditorIni`;
  - `[ModPackages] ModPackages` with `FConfigCacheIni::GetArray`.
- `UEditorEngine::Init` at `0x140db4d30` reads the same `ModPackages` array and
  autoloads the resulting packages unless the `nomodautoload` switch is present.
- `AreScriptPackagesOutOfDate` at `0x140cee6b0` obtains `[ModPackages]` with
  `GetSectionPrivate` and `MultiFind`, then calls
  `AreScriptPackagesOutOfDate_Worker`.
- `UMakeCommandlet::Main` later appends both the normal `EditPackages` list and
  the mod list to its internal package work list before loading and compiling.

The shipping VNEditor contains the corresponding code:

| Shipping function | Preferred VA | RVA | Purpose |
|---|---:|---:|---|
| `FUN_1400b6b10` | `0x1400b6b10` | `0x0b6b10` | Startup `appInit`; selects editor INI paths |
| `FUN_14102c2d0` | `0x14102c2d0` | `0x102c2d0` | Mod stale-package check |
| `FUN_141039150` | `0x141039150` | `0x1039150` | `UMakeCommandlet`-equivalent main routine |
| `FUN_1410f9e30` | `0x1410f9e30` | `0x10f9e30` | `UEditorEngine::Init`-equivalent mod autoload |

The important consequence is that a patch only at the final commandlet read
does not cover every normal incremental-build path. A production solution must
either:

- make the same synthetic value visible through all config reads, or
- force the no-stale-check/full path and deliberately recompile the target, or
- patch the editor Init, stale-check, and commandlet package-copy sites.

## Existing hidden switches

### `EDITORINI=` and `DEFEDITORINI=`

Shipping VNEditor startup parses both strings:

| String | Address in shipping VNEditor | Use |
|---|---:|---|
| `EDITORINI=` | `0x14212bfd0` | Replaces the active `GEditorIni` path |
| `DEFEDITORINI=` | `0x14212c010` | Replaces the default editor INI used as the update base |

`ENGINEINI=`, `DEFENGINEINI=`, `GAMEINI=`, and `DEFGAMEINI=` are also present and
are not relevant to script-package selection.

`EDITORINI=` is real hidden functionality, but it is file-backed. A small
experimental editor INI is not reliable: `appCheckIniForOutdatedness` compares
the selected file with the default editor config. Without a matching
`[IniVersion]`, VNEditor rewrote the 239-byte probe into a full 42 KB editor
config and removed the injected `ModPackages` entry. A tool could copy the
complete editor config and retain the exact version values, but that is still a
temporary INI and may also depend on other user settings.

Paths with spaces are also troublesome because VNEditor's old command-line
parser sees the quote-delimited Windows argument differently from a simple
token. A quote-free path was parsed and shown in `Launch.log`.

### `MODINI`

Actual VNEditor code checks for `MODINI` immediately before selecting the mod
config path. When present, both the stale-check and commandlet use:

```text
..\..\ROGame\Config\ROSDK.ini
```

Relevant shipping addresses:

| Item | Address |
|---|---:|
| `"MODINI"` used by stale check | `0x1428499f8` |
| `"..\..\ROGame\Config\ROSDK.ini"` | `0x142849a08` |
| `"MODINI"` used by commandlet | `0x14284aed0` |
| `"..\..\ROGame\Config\ROSDK.ini"` | `0x14284af30` |

This is an RS2-specific hidden mode rather than a direct package option. The
installed RS2 SDK tree did not contain `ROSDK.ini` during this research. The
mode therefore only moves the requirement to a fixed config file and is not a
fileless solution.

### `nomodautoload`

The `nomodautoload` switch appears in the editor Init path. It prevents package
autoloading from the config list; it does not supply or override package
names. It is useful only as a negative control or when another mechanism has
already handled package loading.

## No direct package switch was found

String and xref inspection found no command-line consumer for:

- `MODPACKAGE=`
- `MODPACKAGES=`
- a package argument parsed by `UMakeCommandlet::Main`;
- an arbitrary `-ini:section.key=value` override for `FConfigCacheIni`.

The commandlet parses `FULL`, `LISTUNREFERENCED`, `nodelete`, and `DEBUG`, but
its package set still comes from config arrays. The repeated `engine-ini:` and
`editor-ini:` strings in the executable name UObject config sources; they are
not per-value command-line overrides.

## Tested file-free-looking alternatives

### NTFS alternate data stream

An alternate stream on the unmodified `VNEditor.exe` was populated with a
complete editor config and selected using a quote-free command line:

```text
-EDITORINI=Binaries\Win64\VNEditor.exe:AircraftModBuild.ini
```

VNEditor accepted the command line and compiled the normal engine/editor
`EditPackages`, but it did **not** compile the requested mod. The stream was not
accepted as an active editor INI. The stream was removed after the test, and
the editor's SHA-256 remained unchanged. This is not a viable workaround.

### Binary string replacement alone

Replacing `ModPackages`, `ROSDK.ini`, or an INI filename is not sufficient.
Those strings only select a lookup key or path. The actual package values are
returned as an array of variable-length `FString` objects and copied into a
larger package work list.

Appending an INI payload to the PE or changing the `EDITORINI` literal does not
create a data source in an addressable UE3 config object and should not be
treated as a simpler patch.

## Minimal runtime patch

### Targeted commandlet hook

For a build tool that intentionally uses `-full`, the smallest patch found is
inside shipping `UMakeCommandlet`.

At `0x1410395cd` the commandlet calls the UE3 config-array reader:

```asm
mov  qword ptr [rsp+20], rbx  ; active mod INI path
lea  r9, [rbp+30]             ; TArray<FString> output
lea  r8, [ModPackagesKey]     ; "ModPackages"
lea  rdx, [ModPackagesSection]
mov  rcx, [GConfig]
call FConfigCacheIni::GetArray
```

The byte sequence and the preferred-base/RVA locations are:

| Point | Preferred VA | RVA |
|---|---:|---:|
| GetArray call | `0x1410395cd` | `0x10395cd` |
| First instruction after the call | `0x1410395d2` | `0x10395d2` |
| End of the mod-array copy loop | `0x1410398e2` | `0x10398e2` |

The hash manifest should include the original bytes around all three points:

```text
VA 0x1410395cd (call site, 16 bytes)
e8 fe 8f fd fe 4c 89 65 80 4c 89 65 88 41 8b f4

VA 0x1410395d2 (post-call hook, 16 bytes)
4c 89 65 80 4c 89 65 88 41 8b f4 48 8b 05 6c a7

VA 0x1410398e2 (restore hook, 16 bytes)
49 8b c4 48 89 85 90 00 00 00 48 63 5d 18 89 9d
```

The prototype should refuse to patch if any signature differs, including when
the executable hash still matches but ASLR is active. ASLR does not change the
bytes or RVAs; only the runtime module base changes.

UE3's array layout is:

```text
TArray<FString>
    +0x00 pointer to contiguous FString entries
    +0x08 int ArrayNum
    +0x0c int ArrayMax

FString
    +0x00 pointer to UTF-16LE data, including trailing NUL
    +0x08 int ArrayNum
    +0x0c int ArrayMax
```

From `0x141039778` to `0x1410398dc`, the commandlet reads every element at
`[rbp+30]` and deep-copies its name into its internal combined package list. By
the time execution reaches `0x1410398e2`, the synthetic input is no longer
needed.

A process-time hook can therefore:

1. Start VNEditor suspended and keep the existing dual-mode pipe protocol.
2. Allocate UTF-16 package names and one contiguous descriptor array in the
   child process.
3. At RVA `0x10395d2`, save the original 16-byte `TArray` value from
   `[RBP+0x30]`.
4. Replace it with the injected `Data`, `ArrayNum`, and `ArrayMax`.
5. At RVA `0x10398e2`, restore the original 16 bytes before UE3 starts using
   or destroying its local config array.

The injected strings remain wrapper-owned and can be released after the second
hook or after process exit. No string or descriptor supplied by the wrapper is
left to Unreal's allocator, so this avoids cross-allocator frees. The editor
still reads `ModPackagesInPath` and `ModOutputDir` from the normal effective
config; the hook replaces only the package-name array.

This is the verified **research prototype** for the current binary:

- only two short-lived memory edits;
- no `ModPackages` entry is required in user config and no config is written;
- no PE bytes are changed on disk;
- the original config array and cleanup behavior are preserved;
- a source package is still loaded and compiled through Unreal's normal code.

The tradeoff is that `-full` is currently required unless the stale-check input
is patched too. `-full` causes the commandlet to bypass the normal
"No scripts need recompiling" shortcut and process the supplied list. The
runtime substitution itself was validated by R1 above.

### Complete incremental-build variant

For normal incremental builds, the same read-after-copy/restore pattern must
also be applied to the mod arrays read by:

- `FUN_14102c2d0`, the `AreScriptPackagesOutOfDate` equivalent;
- `FUN_1410f9e30`, `UEditorEngine::Init`.

Both use the same 16-byte `TArray`/`FString` representation. They retrieve the
array through `GetSectionPrivate` plus `MultiFind`, so patching only the
`GetArray` call is incomplete.

Another candidate is to call `FConfigCacheIni::SetArray` in memory before
`UEditorEngine::Init`, then suppress the config dirty/write path. The
PDB-bearing build proves its signature:

```cpp
FConfigCacheIni::SetArray(
    GConfig,
    L"ModPackages",
    L"ModPackages",
    &InjectedPackages,
    GEditorIni
);
```

In the PDB build that function is at `0x140020a70`. It mutates the cached
config and marks the backing `FConfigFile` dirty. A prototype using this method
must clear or preserve that dirty state and guarantee that config flushing is
disabled. It is potentially one hook with complete coverage, but it carries
more ownership and persistence risk than the transient array-copy patch.
The equivalent function address in this shipping VNEditor has not yet been
mapped by a symbol-preserving comparison.

### Persistent PE patch

The same two-point technique can be encoded into a copied executable by
adding an executable section and replacing the instructions at the two hook
RVAs with relative jumps. This is **not recommended first**:

- it invalidates any signature or publisher metadata;
- it is version- and hash-specific;
- it must preserve stack/register state and relocation;
- Steam/game repair may replace the executable;
- arbitrary package names must be encoded into the patched image.

A process-time hook in the already hash-pinned console wrapper gives the same
result while leaving the shipped executable unchanged.

## Proposed wrapper interface

The following interface separates wrapper concerns from UE3 config details:

```text
VNEditorConsoleWrapper.exe
  --editor-path <VNEditor.exe>
  --working-directory <game root>
  --mod-package AircraftMod
  [--mod-package OtherPackage ...]
  --arguments-json ["make","-useunpublished","-FORCELOGFLUSH","-log"]
```

Implementation requirements:

1. Verify the exact VNEditor SHA-256 and length before patching.
2. Create VNEditor suspended.
3. Resolve its module base and calculate every RVA at runtime.
4. Validate the original bytes at both hook points.
5. Allocate package descriptors and UTF-16 strings in the child.
6. Install the first and second hooks, or an equivalent debugger event shim.
7. Resume VNEditor only after both hooks and the payload are installed.
8. Fail closed if any byte signature, address, or allocator assumption changes.
9. Keep `make`, `-useunpublished`, `-FORCELOGFLUSH`, and `-log` in the editor
   arguments; `-log` is useful when researching failures and is independently
   present in the logged command line.
10. Never use a temporary INI, add `ModPackages` to user config, or patch the
    original executable on disk.

## Suggested next steps

1. **Promote the verified prototype into a separate wrapper path.** Add
   `--mod-package` but keep the feature disabled unless an exact hash and byte
   signature match. Preserve the successful `AircraftMod`/no-`VNBR` test as an
   integration scenario.
2. **Reuse the existing lifecycle instead of the temporary wait harness.** The
   wrapper already starts VNEditor with `CREATE_SUSPENDED`, which is the correct
   point to allocate payload memory, patch the two RVAs, and resume. Keep its
   dual-mode pipe, `WaitForExitAsync`, and error reporting.
3. **Instrument the prototype with explicit phase failures.** Report failures
   for hash mismatch, original-byte mismatch, remote allocation, protection
   changes, first-hook execution, second-hook restoration, pipe connection,
   and commandlet exit. A silent mismatch must never look like a successful
   build.
4. **Validate with an isolated account.** Remove `ModPackages` from a copied
   test `ROEditor.ini`, compile with `AircraftMod -full -nomodautoload`, and
   confirm from `Launch.log` that the target follows the standard package list.
   This distinguishes commandlet injection from editor-init autoloading.
5. **Compare before/after state.** Hash VNEditor and `ROEditor.ini` before and
   after every test. Confirm no config write, no alternate stream, no leftover
   child process, and no wrapper-owned memory after exit.
6. **Then solve incremental behavior.** Map the equivalent post-`MultiFind`
   loops in `FUN_14102c2d0` and `FUN_1410f9e30`, or finish the in-memory
   `SetArray` plus dirty/flush suppression prototype. Do not remove `-full`
   until the stale-check and autoload paths have their own acceptance test.
7. **Persist support only behind a manifest.** Store editor hash, PE length,
   module RVAs, expected bytes, and tested wrapper protocol version in a
   versioned manifest. A different editor build should fail with an instruction
   to run static analysis, not attempt to guess shifted addresses.
8. **Reconsider a PE patch only after the runtime proof.** If the runtime
   prototype works, on-disk patching offers little benefit and adds
   signature, Steam repair, and distribution problems.

The concrete C# shape for steps 1-3, including source-code examples, is in the
[implementation appendix](appendices/MODPACKAGES_CSHARP_IMPLEMENTATION_APPENDIX.md).
The appendix also defines the future versioned-patch-package model: exact
VNEditor hash, immutable per-version offsets and byte guards, reviewable
versioned assembly sources, preassembled/generated blob data, and runtime
template relocation.

## Open questions

- Can `UEditorEngine::Init` be safely left unchanged because `UMakeCommandlet`
  loads the target package itself, or are dependencies/preloaded class tables
  required for some mods?
- What is the exact shipping address and state-management requirement for
  `FConfigCacheIni::SetArray` in VNEditor?
- Is there a no-write variant of `SetArray`, a configuration-cache dirty flag,
  or a process-exit config-flush guard that can be safely controlled?
- Is a two-site inline trampoline stable enough, or is a Windows debug-event
  shim simpler and safer for rare commandlet launches?
- Do editor updates preserve the call sites but shift RVAs, or do they alter the
  local stack-frame layout and ABI sequence as well?

## Validation plan

1. Start from a copy of `ROEditor.ini` in an isolated test account with no
   `ModPackages` entries.
2. Invoke the runtime shim with `AircraftMod` and `-full -log`.
3. Verify that only `AircraftMod` follows the standard `EditPackages` in
   `Launch.log`.
4. Verify an unrelated configured source package is not compiled.
5. Repeat without `-full` after implementing the stale-check/editor-init hooks.
6. Touch one AircraftMod `.uc` file and verify an incremental `make -log`
   recompiles only that mod.
7. Check editor SHA-256 and the original user `ROEditor.ini` before and after.
8. Verify the child process, injected allocation, pipe, and wrapper all exit.

## Rejected conclusions

- PE subsystem patching is unrelated to package selection.
- `-unattended` does not inject a package.
- `-nomodautoload` removes packages; it does not add them.
- `-EDITORINI=` is useful to choose a full alternate config but does not remove
  the config-file dependency.
- `-MODINI` is a fixed-path SDK config selector, not a package argument.
- NTFS alternate streams did not work as `EDITORINI`.
- No binary patch should be installed without the editor hash/bytes guards
  because the relevant RVAs changed across the inspected PDB UDK, stock UDK,
  and shipping VNEditor builds.
