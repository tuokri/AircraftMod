# C# implementation appendix for process-time ModPackages injection

This appendix is a reference for implementing the verified process-time
`TArray<FString>` substitution in `VNEditorConsoleWrapper`. It complements
[the reverse-engineering record](../MODPACKAGES_INJECTION_RESEARCH.md) and is
not a second patch design.

The production target is **process-memory patching**, not modification of the
VNEditor PE on disk. The executable remains hash-identical and Steam-repairable.

## Reference source files

- [`NativeMethodsExample.cs`](../examples/ModPackageInjection/NativeMethodsExample.cs)
  contains the Win32/NT P/Invoke declarations.
- [`RemoteModPackageInjectorExample.cs`](../examples/ModPackageInjection/RemoteModPackageInjectorExample.cs)
  contains the manifest, file guards, payload layout, x64 trampolines, and
  transaction/rollback logic.

The files are intentionally outside the production `.csproj`. They target the
same .NET 10/ C# 14 assumptions as the wrapper and should be copied into a
Windows-only internal component after design review. Treat them as a precise
reference implementation, not a claim that the incremental-build work is
complete.

## Integration point in the existing wrapper

`DualModeLauncher.RunAsync` already has the required synchronization point:

```csharp
var started = StartSuspended(applicationPath, workingDirectory, arguments);
using var nativeProcess = started.Process;
using var nativeThread = started.Thread;
```

The injector must run after `StartSuspended` and before this line:

```csharp
uint previousSuspendCount =
    NativeMethods.ResumeThread(nativeThread.DangerousGetHandle());
```

A production sequence should be:

```csharp
var started = StartSuspended(applicationPath, workingDirectory, arguments);
using var nativeProcess = started.Process;
using var nativeThread = started.Thread;

try
{
    if (modPackages.Count != 0)
    {
        ModPackageHookManifest manifest =
            ModPackageHookManifests.FindForEditor(applicationPath);
        RemoteModPackageInjector.Install(
            nativeProcess,
            applicationPath,
            modPackages,
            manifest);
    }

    // Existing named-pipe/event creation, task startup, and ResumeThread.
}
catch
{
    // Existing StopProcessAsync cleanup terminates a never-resumed child.
    throw;
}
```

Create the pipe and event before `ResumeThread`, exactly as the wrapper does
today. The injector does not alter that protocol.

The preferred command-line contract is:

```text
VNEditorConsoleWrapper.exe
  --editor-path <path>
  --working-directory <path>
  --mod-package AircraftMod
  [--mod-package OtherPackage ...]
  --arguments-json ["make","-useunpublished","-full","-FORCELOGFLUSH","-log"]
```

Until the stale-check/editor-init hooks are added, the wrapper must require
`-full` whenever `--mod-package` is used. Failing to supply `-full` should be
an argument error, not a silent fallback to config-driven selection.

## Manifest

Keep every binary-specific fact in one immutable record rather than scattering
literal addresses through the injector. A JSON form could be:

```json
{
  "schemaVersion": 1,
  "editor": {
    "sha256": "53C7BCAB5765F780443E7503AAFD7E34FA53429FD19B76B066B3397A7CE40D5C",
    "length": 57972224,
    "architecture": "x86-64",
    "preferredImageBase": "0x140000000"
  },
  "makeCommandlet": {
    "callRva": "0x10395cd",
    "callBytes": "E8FE8FFDFE4C8965804C896588418BF4",
    "firstHookRva": "0x10395d2",
    "firstHookBytes": "4C8965804C896588418BF4488B056CA7",
    "firstReplayLength": 11,
    "firstContinuationRva": "0x10395dd",
    "secondHookRva": "0x10398e2",
    "secondHookBytes": "498BC44889859000000048635D18899D",
    "secondReplayLength": 10,
    "secondContinuationRva": "0x10398ec"
  }
}
```

Validation order:

1. Read the file length and SHA-256 before launching VNEditor, if possible.
2. Fail with the exact editor path if no manifest exists for the hash.
3. Start VNEditor suspended.
4. Resolve the live module base from the x64 PEB.
5. Read all expected byte ranges from the child and compare them exactly.
6. Only then allocate or write hook state.

The call-site bytes are useful forensic evidence but the live injection path
does not modify the call. The two hook signatures are mandatory. A matching
hash and a mismatching process byte range is still a hard failure.

## Future improvement: versioned patch packages

The first implementation may keep one verified profile inline, but long-term
support should treat every VNEditor build as a separately versioned target.
Hash is the identity: editor version text, compile timestamp, Steam build ID,
or Changelist number may aid diagnostics but must not select a patch on their
own.

A future patch package should have one manifest and all binary-specific
material for exactly one editor hash:

```text
patches/
  vneditor/
    53c7bcab5765f780/
      manifest.json
      commandlet-hooks.asm
      commandlet-hooks.bin
      symbols.txt
      tests/
```

`manifest.json` should contain:

- exact SHA-256 and PE length;
- architecture and pointer width;
- every `GConfig`/commandlet/editor-init/stale-check RVA used by the strategy;
- expected byte guards;
- instruction replay lengths and continuation RVAs;
- the IDs and offsets of the trampoline templates;
- required UE3 layout assumptions, such as `TArray` and `FString` strides;
- supported build modes (`-full`, incremental, release, stripped source);
- feature status and the research/acceptance-test record.

Do not copy offsets into C# branches such as `if (version == 7258)`. The
loader should hash the executable, select the matching profile by exact hash,
load that profile's immutable inline data/file, and fail closed if no profile
matches.

### Assembly source, assembled bytes, and runtime selection

All hook code for a profile should be stored as reviewable assembly and/or a
reviewed machine-code blob. A suitable assembly source could look like:

```asm
; commandlet-hooks.asm -- placeholders are resolved by the patch builder
make_commandlet_enter:
    mov rax, imm64 saved_array
    mov rcx, [rbp+0x30]
    mov [rax], rcx
    mov rcx, [rbp+0x38]
    mov [rax+0x08], rcx
    mov rax, imm64 injected_array
    mov rcx, [rax]
    mov [rbp+0x30], rcx
    mov rcx, [rax+0x08]
    mov [rbp+0x38], rcx
    ; Profile supplies the exact original replay bytes here.
    ; jmp to profile-specific continuation.
```

### Managed C# instruction emitter

A managed instruction emitter is ordinary C# code that serializes a restricted
set of x86-64 instructions into a `byte[]`. It is not .NET JIT, it does not
compile unmanaged code, and it does not execute code in the wrapper. The
resulting bytes are written only to the suspended editor process.

The emitter should expose semantic operations rather than accept arbitrary
assembly text:

```csharp
var code = new X64Emitter();

code.MovRaxImmediate64(savedArrayAddress);
code.LoadFromRbp(Register.Rcx, 0x30);
code.StoreAtRax(Register.Rcx, displacement: 0x00);
code.Replay(manifest.FirstReplayBytes);
code.JumpAbsolute(firstContinuationAddress);

byte[] trampoline = code.ToArray();
```

Each method should emit one auditable encoding. For example:

```csharp
public X64Emitter MovRaxImmediate64(ulong value)
{
    Emit(0x48, 0xB8);
    EmitUInt64LittleEndian(value);
    return this;
}

public X64Emitter LoadRcxFromRbp(sbyte displacement)
{
    Emit(0x48, 0x8B, 0x4D, unchecked((byte)displacement));
    return this;
}
```

The required initial instruction surface can remain deliberately small:

- `mov r64, imm64`;
- a few `mov r64, [rbp+disp8]` and `[rbp+disp8], r64` forms;
- a few `mov r64, [rax+disp8]` and `[rax+disp8], r64` forms;
- replaying immutable original instruction bytes from the selected manifest;
- `jmp rax`;
- `jmp rel32` for the original patch site to the remote trampoline.

Unsupported registers, displacement widths, or encodings should cause an
exception rather than silently expanding into a second general-purpose
assembler. The production injector is allowed to require exactly the
instruction forms demonstrated by its versioned profiles.

### Runtime versus build-time emitter roles

The recommended pipeline has both a build-time validation role and a runtime
encoding role:

```text
versioned profile (.asm + manifest + guard/replay bytes)
                    |
                    v
          build-time validation tool
          - parse restricted syntax
          - encode a template
          - verify guard/replay lengths
          - compare independent expected encoding
                    |
                    v
  source/profile review; no binary blob needs to be stored

runtime wrapper
  editor SHA-256
      -> select profile
      -> read live module base and allocate payload
      -> relocate 64-bit placeholders
      -> managed C# emitter
      -> validate length/guards
      -> WriteProcessMemory
```

The **runtime emitter** is responsible for live data:

- the module-specific continuation address;
- the remotely allocated saved-array address;
- the remotely allocated injected-array address;
- final `rel32` displacement to the remote trampoline;
- `FString` and package-name payload addresses.

The **build-time tool** is responsible for correctness checks:

- validating the profile's restricted assembly description;
- proving all replayed original instructions have the declared lengths;
- generating or checking the expected template encoding;
- ensuring every placeholder is relocatable and typed;
- optionally generating a reviewable C# profile initializer.

This avoids committing `.bin` blobs while also avoiding an external assembler
dependency during normal builds. A runtime `.asm` parser is not required: the
profile manifest can identify a supported template, and the C# emitter can
implement that template directly. If readable `.asm` is retained, the build
tool should verify that it maps to the same template rather than letting the
wrapper interpret arbitrary assembly at runtime.

### Recommended first implementation

Use a managed runtime emitter and a small build-time validator. Do not start
with AsmJit, Keystone, NASM, or a generic assembly parser. They become useful
only if future profiles require substantially more instruction diversity than
the restricted emitter can safely express.

Three delivery models are reasonable:

1. **Source-of-truth assembly assembled at build time.** The assembly tool
   resolves placeholders, emits fixed byte blobs, and the wrapper embeds or
   loads those blobs. This is the preferred production form because runtime
   does not depend on an assembler.
2. **Versioned inline C# byte tables generated from assembly.** Generated files
   preserve reviewability while requiring no external profile files at runtime.
   Include the template hash and source revision so generated output can be
   reproduced.
3. **Versioned assembly compiled/JIT-assembled at runtime.** This is useful
   for research tools but creates an assembler dependency, startup cost, and a
   larger trust boundary. If used, pass the selected manifest to the assembler,
   verify the produced template bytes, and never interpret arbitrary `.asm`
   files supplied alongside an editor.

UE3 hook continuations and stored descriptor addresses are process-specific.
They should not be represented as permanently fixed machine-code addresses.
Use relocatable placeholders for `moduleBase + continuationRva`, saved-array
storage, and injected-array storage, then patch those 64-bit fields while
building the final remote trampoline bytes.

There is no need to JIT unmanaged `.asm` merely to create these short stubs.
The existing code generator can emit `mov reg, imm64`/`jmp rax` templates from
a manifest. Runtime assembly is optional convenience, whereas exact versioned
guard bytes and a reproducible assembler output are the important invariants.

### Required selection and trust rules

1. Hash selection happens before patch installation.
2. A profile is immutable once published; a changed editor gets a new directory
   and manifest rather than mutating old offsets.
3. Profile payloads are checked with a manifest digest or signed/reviewed
   build artifact.
4. The selected profile revalidates every expected byte range in the suspended
   process.
5. Unknown hashes exit with a clear "unsupported VNEditor hash" error and no
   fallback to the nearest version.
6. Runtime-generated trampolines are constrained by a profile-defined template
   ID and size; arbitrary machine code is never accepted from user input.
7. The profile records which features are supported. For example, a profile
   with only `makeCommandlet` hooks must reject incremental use while requiring
   `-full`.
8. Adding support for a new editor build requires a fresh reverse-engineering
   pass, byte guards, and the full process integration test.

### Separation of concerns

```text
Versioned profile data:
  - VNEditor hash/length
  - RVA values
  - original byte signatures
  - replay lengths
  - supported command mode
  - trampoline template/assembly revision

Runtime injector logic:
  - process creation and suspension
  - image-base lookup
  - allocation and protection changes
  - payload construction for requested package names
  - placeholder relocation
  - rollback and process cleanup
  - output pipe lifecycle
```

This keeps future UDK/VNEditor differences as data and prevents version
specific offsets from being compiled directly into generic process-management
code. It also makes review easier: a profile update shows only the changed
binary facts and reviewed template bytes, while the injector remains stable.

## P/Invoke and process inspection

The example declarations use:

| API | Purpose |
|---|---|
| `NtQueryInformationProcess(..., ProcessBasicInformation)` | Obtain the PEB address while the child is suspended |
| `ReadProcessMemory` | Read the image base, hook guards, or recovery bytes |
| `WriteProcessMemory` | Write payload, trampolines, and five-byte jumps |
| `VirtualAllocEx` | Allocate rel32-reachable RW payload and code pages |
| `VirtualProtectEx` | Make trampoline code RX and temporarily make hook bytes writable |
| `FlushInstructionCache` | Publish trampoline and hook writes to the child CPU |
| `VirtualFreeEx` | Optional best-effort cleanup if the child has not already exited |

For an x64 UE3 process, `PEB.ImageBaseAddress` is at `PEB+0x10` and is eight
bytes. Do not use the executable's preferred base as the runtime base because
ASLR can relocate the module. RVAs are calculated as:

```text
live address = PEB.ImageBaseAddress + manifest RVA
```

The process must be `CREATE_SUSPENDED`. Reading the PEB from a fully running
process is possible, but patching module code concurrently would introduce a
race with startup and is not an acceptable implementation.

## Remote memory layout

For `N` requested packages, use this UE3-compatible layout:

```text
payloadBase
+0x00  TArray<FString>.Data    = payloadBase + 0x10
+0x08  TArray<FString>.ArrayNum = N
+0x0c  TArray<FString>.ArrayMax = N

+0x10  FString[0]
       +0x00 pointer to UTF-16LE "Package0\0"
       +0x08 ArrayNum, including terminating NUL
       +0x0c ArrayMax, including terminating NUL

+0x20  FString[1]
       ...

<16-byte-aligned string data>
<16-byte aligned 2-QWORD saved original TArray descriptor>
```

Rules:

1. Encode every string as little-endian UTF-16 with one terminating NUL.
2. Set `FString.ArrayNum` and `ArrayMax` to the number of 16-bit code units,
   including that NUL.
3. Reject empty names and names containing an embedded NUL.
4. Keep descriptors contiguous because the commandlet indexes them as
   `Data + index * 0x10`.
5. Do not allocate the injected `FString` buffers through Unreal's allocator.
6. Do not allow Unreal to own or destroy the injected descriptors.
7. Restore the original `TArray` descriptor in the second trampoline before
   Unreal's local cleanup path can observe the injected one.

The example constructor first computes payload offsets, allocates the remote
block, and then writes absolute pointers. Merely serializing relative offsets
would produce an invalid `FString` array.

## x64 trampoline details

### First hook at RVA `0x10395d2`

Original instructions:

```asm
4c 89 65 80       mov [rbp-0x80], r12
4c 89 65 88       mov [rbp-0x78], r12
41 8b f4          mov esi, r12d
```

The 5-byte relative jump overwrites only the first instruction plus one byte
of the second. The trampoline therefore executes all three original
instructions (11 bytes) before the absolute continuation jump.

Before replaying them, it:

```asm
; Save Unreal's output TArray<FString>.
mov rax, imm64 savedDescriptor
mov rcx, [rbp+0x30]
mov [rax], rcx
mov rcx, [rbp+0x38]
mov [rax+8], rcx

; Install wrapper-owned descriptor.
mov rax, imm64 injectedDescriptor
mov rcx, [rax]
mov [rbp+0x30], rcx
mov rcx, [rax+8]
mov [rbp+0x38], rcx
```

Then:

```asm
mov [rbp-0x80], r12
mov [rbp-0x78], r12
mov esi, r12d
mov rax, imm64 firstContinuation
jmp rax
```

`firstContinuation` is `moduleBase + 0x10395dd`.

### Second hook at RVA `0x10398e2`

Original instructions:

```asm
49 8b c4                mov rax, r12
48 89 85 90 00 00 00    mov [rbp+0x90], rax
```

The trampoline first restores the saved 16-byte descriptor:

```asm
mov rax, imm64 savedDescriptor
mov rcx, [rax]
mov [rbp+0x30], rcx
mov rcx, [rax+8]
mov [rbp+0x38], rcx
```

It then replays all 10 original bytes and jumps to
`moduleBase + 0x10398ec`.

Do not shorten the replay to the five overwritten bytes. The jump also
straddles instruction boundaries; replaying only the overwrite region would
lose or corrupt the second instruction at both sites.

## Allocation and memory protection

Allocate in this order:

1. remote RW payload;
2. remote RW trampoline page;
3. write both;
4. change trampoline page to `PAGE_EXECUTE_READ`;
5. temporarily change each five-byte hook range to
   `PAGE_EXECUTE_READWRITE`;
6. write and flush each `E9 rel32` jump;
7. restore each hook page's original protection.

The trampoline can remain in one allocation even though both hooks jump into
it. The two code addresses do not need 16-byte alignment; instruction starts
must only be exactly the addresses encoded in each jump.

Preferred payload/trampoline allocations are within 512 MiB of the image base,
using 64-KiB-aligned candidates. Before installation, calculate every rel32
displacement and require:

```csharp
displacement is >= Int32.MinValue and <= Int32.MaxValue
```

Do not use a fixed absolute payload address.

## Transaction and rollback rules

Before resume, failure of any step should be fatal:

- editor hash/length mismatch;
- unavailable manifest;
- PEB/image-base read failure;
- either byte guard mismatch;
- remote allocation failure;
- payload/trampoline write failure;
- rel32 distance failure;
- first/second hook protection failure;
- cache-flush failure.

Because the process is suspended, it is safe to terminate rather than leave a
partially patched child. Best-effort rollback should:

1. restore the second hook's original five bytes if it was patched;
2. restore the first hook's original five bytes if it was patched;
3. restore page protections;
4. terminate the suspended child through existing wrapper cleanup;
5. free remote pages if the process remains alive long enough for the call.

Process exit releases remote allocations automatically. Do not attempt to free
payload pages while the editor is still running unless execution of the
second trampoline has been proven complete.

After resume, a zero editor exit is not enough to prove restoration. The
production wrapper should read the result log or retain its phase markers.
At minimum, a successful integration test must observe the requested mod
heading and package-save line.

## Wrapper lifecycle and error reporting

Reuse, rather than duplicate, the following existing features:

- PID-specific `*cout` pipe;
- `dualmode_die_event{pid}` event;
- asynchronous pipe reading;
- `Process.WaitForExitAsync`;
- output forwarding and color record decoding;
- child-tree termination after setup failure;
- propagation of VNEditor's nonzero exit code.

The temporary R1 harness timed out in its independent wait API after the
editor had already logged a clean exit. Do not copy that wait code. The C#
wrapper's current process object/pipeline is the authoritative lifecycle.

## `build.ps1` plumbing

The PowerShell entry point should:

1. parse `--mod-package` as a repeatable argument;
2. stop passing the package list through an INI preflight;
3. append one `--mod-package <name>` pair per package to wrapper arguments;
4. ensure the editor arguments contain `make`, `-full`, `-useunpublished`,
   `-FORCELOGFLUSH`, and optionally `-log`;
5. treat `--release`/`-stripsource` independently.

A future multi-mod build should preserve the requested order. The injected
UE3 array is an ordered `TArray`; it should not be converted to a set.

## Required tests

### Native component tests

1. Encode one ASCII name and assert the exact `TArray`/`FString` bytes,
   including terminating NUL and all 16-bit counts.
2. Encode multiple names and assert descriptor/string offsets.
3. Generate each trampoline and compare it with an independently written
   expected instruction sequence.
4. Verify a rel32 distance exactly inside and outside the 32-bit range.
5. Reject null, empty, and embedded-NUL package names.
6. Refuse a wrong file hash, length, or hook guard without touching process
   memory.

### Process integration test

Run against the hash-pinned editor with:

```text
make -useunpublished -full -FORCELOGFLUSH -log
```

and injected package `AircraftMod`.

Expected:

1. `Launch.log` contains the normal engine/editor packages.
2. It contains one `AircraftMod - Release` heading.
3. It contains a save of `AircraftMod.u`.
4. It does not contain a `VNBR - Release` heading when only
   `AircraftMod` was injected.
5. The editor process and wrapper both exit.
6. VNEditor SHA-256 is unchanged.
7. The user `ROEditor.ini` hash is unchanged.
8. No alternate data stream or temporary INI exists.

### Independent configuration test

Run with an isolated `ROEditor.ini` that has no `[ModPackages]` package entry
and with both `-full -nomodautoload`. This separates commandlet injection from
UEditorEngine autoloading. The target should still compile if
`ModPackagesInPath` and `ModOutputDir` remain available from the effective
editor configuration.

### Incremental-build test

Do not remove `-full` until equivalent hooks or an in-memory `SetArray`
strategy cover:

- `AreScriptPackagesOutOfDate` / shipping `FUN_14102c2d0`;
- `UEditorEngine::Init` / shipping `FUN_1410f9e30`;
- normal package autoload and dependency ordering.

Touch one source file, run ordinary `make`, and prove that exactly the intended
mod is selected for recompilation.

## Persistent PE patching

The same trampoline idea can be placed in a copied executable, but this
appendix does not recommend it. A persistent patch would need:

- a writable/executable new section or cave;
- an import-free x64 trampoline;
- package-name data encoded per target set;
- relocations and checksum updates where applicable;
- publication of a patched copy;
- signature loss and antivirus false-positive handling;
- a new patch for every VNEditor hash.

Process-time injection is smaller, reversible, and already fits the suspended
process architecture of the wrapper. Persistent PE patching should be
revisited only if an external consumer cannot permit process-memory writes.
