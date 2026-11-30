// Copyright (c) 2026 Tuomo Kriikkula
//
// MIT License
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AircraftMod.Build.Examples;

// Reference appendix only. Install this before the production wrapper calls
// ResumeThread. The current manifest is valid only for the SHA-256 it names.
internal static class RemoteModPackageInjectorExample
{
    internal static HookManifest VnEditor2026_11_30 { get; } = new(
        Sha256Hex: "53C7BCAB5765F780443E7503AAFD7E34FA53429FD19B76B066B3397A7CE40D5C",
        FileLength: 57_972_224,
        FirstHookRva: 0x10395d2,
        FirstExpectedBytes: Convert.FromHexString(
            "4C8965804C896588418BF4488B056CA7"),
        FirstReplayedLength: 11,
        FirstContinuationRva: 0x10395dd,
        SecondHookRva: 0x10398e2,
        SecondExpectedBytes: Convert.FromHexString(
            "498BC44889859000000048635D18899D"),
        SecondReplayedLength: 10,
        SecondContinuationRva: 0x10398ec);

    internal static void Install(
        SafeProcessHandle process,
        string editorPath,
        IReadOnlyList<string> packageNames,
        HookManifest? manifest = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentException.ThrowIfNullOrWhiteSpace(editorPath);
        ArgumentNullException.ThrowIfNull(packageNames);

        manifest ??= VnEditor2026_11_30;
        ValidateEditorFile(editorPath, manifest);
        string[] packages = ValidatePackageNames(packageNames);
        nint processHandle = process.DangerousGetHandle();
        ulong imageBase = GetImageBase(processHandle);
        nint firstHook = AddRva(imageBase, manifest.FirstHookRva);
        nint secondHook = AddRva(imageBase, manifest.SecondHookRva);

        // Read both signatures before making any process-memory changes.
        if (!ReadBytes(processHandle, firstHook, manifest.FirstExpectedBytes.Length)
                .AsSpan()
                .SequenceEqual(manifest.FirstExpectedBytes))
        {
            throw new InvalidOperationException("VNEditor first-hook signature did not match.");
        }
        if (!ReadBytes(processHandle, secondHook, manifest.SecondExpectedBytes.Length)
                .AsSpan()
                .SequenceEqual(manifest.SecondExpectedBytes))
        {
            throw new InvalidOperationException("VNEditor second-hook signature did not match.");
        }

        byte[] payloadSizing = BuildPayload(
            packages,
            payloadAddress: 0,
            out int savedArrayOffset);
        nint payloadAddress = AllocateNearImage(
            processHandle,
            imageBase,
            payloadSizing.Length);
        nint codeAddress = AllocateNearImage(processHandle, imageBase, 0x1000);

        try
        {
            byte[] payload = BuildPayload(
                packages,
                checked((ulong)payloadAddress),
                out _);
            WriteBytes(processHandle, payloadAddress, payload);

            ulong savedArrayAddress = checked((ulong)payloadAddress + (ulong)savedArrayOffset);
            ulong injectedArrayAddress = (ulong)payloadAddress;
            byte[] firstTrampoline = BuildFirstTrampoline(
                savedArrayAddress,
                injectedArrayAddress,
                manifest.FirstExpectedBytes.AsSpan(0, manifest.FirstReplayedLength),
                imageBase + manifest.FirstContinuationRva);
            byte[] secondTrampoline = BuildSecondTrampoline(
                savedArrayAddress,
                manifest.SecondExpectedBytes.AsSpan(0, manifest.SecondReplayedLength),
                imageBase + manifest.SecondContinuationRva);

            WriteBytes(processHandle, codeAddress, firstTrampoline);
            nint secondCodeAddress = checked(codeAddress + firstTrampoline.Length);
            WriteBytes(processHandle, secondCodeAddress, secondTrampoline);
            if (!InjectionNativeMethods.VirtualProtectEx(
                    processHandle,
                    codeAddress,
                    checked((nuint)(firstTrampoline.Length + secondTrampoline.Length)),
                    InjectionNativeMethods.PageExecuteRead,
                    out _))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Failed to make the remote trampolines executable.");
            }

            // This is the transaction boundary. On any second-hook failure the
            // first five bytes are restored before the suspended process is
            // terminated by the wrapper.
            try
            {
                PatchHook(processHandle, firstHook, codeAddress);
                PatchHook(processHandle, secondHook, secondCodeAddress);

                if (!InjectionNativeMethods.FlushInstructionCache(
                        processHandle,
                        codeAddress,
                        checked((nuint)(firstTrampoline.Length + secondTrampoline.Length))))
                {
                    throw new Win32Exception(
                        Marshal.GetLastWin32Error(),
                        "Failed to flush the remote trampoline instruction cache.");
                }
            }
            catch
            {
                RestoreHookSafely(processHandle, secondHook, manifest.SecondExpectedBytes);
                RestoreHookSafely(processHandle, firstHook, manifest.FirstExpectedBytes);
                throw;
            }
        }
        catch
        {
            // The process remains suspended here. Terminating it is the
            // wrapper's responsibility; that also releases both allocations.
            throw;
        }
    }

    private static void ValidateEditorFile(string editorPath, HookManifest manifest)
    {
        var file = new FileInfo(editorPath);
        if (file.Length != manifest.FileLength)
        {
            throw new InvalidOperationException(
                $"VNEditor length mismatch: expected {manifest.FileLength}, " +
                $"found {file.Length}.");
        }

        using FileStream stream = File.OpenRead(editorPath);
        string actualHash = Convert.ToHexString(SHA256.HashData(stream));
        if (!actualHash.Equals(manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"VNEditor SHA-256 mismatch: expected {manifest.Sha256Hex}, " +
                $"found {actualHash}.");
        }
    }

    private static string[] ValidatePackageNames(IReadOnlyList<string> packageNames)
    {
        if (packageNames.Count == 0)
        {
            throw new ArgumentException("At least one mod package is required.");
        }

        var packages = new string[packageNames.Count];
        for (int index = 0; index < packageNames.Count; index++)
        {
            string package = packageNames[index]
                ?? throw new ArgumentException("Mod package names cannot be null.");
            if (package.Length == 0 || package.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("Mod package names must be nonempty and cannot contain NUL.");
            }
            packages[index] = package;
        }
        return packages;
    }

    private static ulong GetImageBase(nint process)
    {
        int status = InjectionNativeMethods.NtQueryInformationProcess(
            process,
            0,
            out InjectionNativeMethods.ProcessBasicInformation information,
            Marshal.SizeOf<InjectionNativeMethods.ProcessBasicInformation>(),
            out _);
        if (status != 0)
        {
            throw new InvalidOperationException(
                $"NtQueryInformationProcess failed with NTSTATUS 0x{status:X8}.");
        }

        byte[] bytes = ReadBytes(process, information.PebBaseAddress + 0x10, sizeof(ulong));
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    private static byte[] BuildPayload(
        string[] packages,
        ulong payloadAddress,
        out int savedArrayOffset)
    {
        int descriptorOffset = 0x10;
        int stringOffset = descriptorOffset + checked(packages.Length * 0x10);
        byte[][] encodedNames = new byte[packages.Length][];
        int cursor = stringOffset;
        for (int index = 0; index < packages.Length; index++)
        {
            encodedNames[index] = Encoding.Unicode.GetBytes(packages[index] + '\0');
            cursor = checked(cursor + encodedNames[index].Length);
        }

        savedArrayOffset = Align(cursor, 0x10);
        byte[] payload = new byte[checked(savedArrayOffset + 0x10)];

        // The TArray<FString> descriptor points at the contiguous FString array.
        BinaryPrimitives.WriteUInt64LittleEndian(
            payload,
            checked(payloadAddress + 0x10));
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0x08), packages.Length);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0x0c), packages.Length);

        // String pointers and counts are filled after the remote payload address
        // is known. Keeping offsets here documents the exact UE3 ownership layout.
        for (int index = 0; index < encodedNames.Length; index++)
        {
            int descriptor = descriptorOffset + index * 0x10;
            BinaryPrimitives.WriteUInt64LittleEndian(
                payload.AsSpan(descriptor),
                checked(payloadAddress + (ulong)stringOffset));
            int characterCount = encodedNames[index].Length / sizeof(char);
            BinaryPrimitives.WriteInt32LittleEndian(
                payload.AsSpan(descriptor + 0x08),
                characterCount);
            BinaryPrimitives.WriteInt32LittleEndian(
                payload.AsSpan(descriptor + 0x0c),
                characterCount);
            encodedNames[index].CopyTo(payload.AsSpan(stringOffset));
            stringOffset += encodedNames[index].Length;
        }

        return payload;
    }

    private static nint AllocateNearImage(nint process, ulong imageBase, int size)
    {
        // These are relative candidates, not absolute ASLR assumptions. A
        // 512-MiB maximum displacement keeps every rel32 jump representable.
        for (ulong displacement = 0x05000000;
             displacement <= 0x20000000;
             displacement += 0x01000000)
        {
            nint allocation = InjectionNativeMethods.VirtualAllocEx(
                process,
                AddRva(imageBase, displacement),
                checked((nuint)size),
                InjectionNativeMethods.MemCommit | InjectionNativeMethods.MemReserve,
                InjectionNativeMethods.PageReadWrite);
            if (allocation != 0)
            {
                return allocation;
            }
        }

        throw new Win32Exception(
            Marshal.GetLastWin32Error(),
            "Failed to allocate a rel32-reachable remote block.");
    }

    private static byte[] BuildFirstTrampoline(
        ulong savedArrayAddress,
        ulong injectedArrayAddress,
        ReadOnlySpan<byte> replayedInstructions,
        ulong continuationAddress)
    {
        var code = new List<byte>(64);
        AppendMovRaxImm64(code, savedArrayAddress);
        code.AddRange([0x48, 0x8B, 0x4D, 0x30]); // mov rcx, [rbp+30]
        code.AddRange([0x48, 0x89, 0x08]);       // mov [rax], rcx
        code.AddRange([0x48, 0x8B, 0x4D, 0x38]); // mov rcx, [rbp+38]
        code.AddRange([0x48, 0x89, 0x48, 0x08]); // mov [rax+8], rcx
        AppendMovRaxImm64(code, injectedArrayAddress);
        code.AddRange([0x48, 0x8B, 0x08]);       // mov rcx, [rax]
        code.AddRange([0x48, 0x89, 0x4D, 0x30]); // mov [rbp+30], rcx
        code.AddRange([0x48, 0x8B, 0x48, 0x08]); // mov rcx, [rax+8]
        code.AddRange([0x48, 0x89, 0x4D, 0x38]); // mov [rbp+38], rcx
        code.AddRange(replayedInstructions.ToArray());
        AppendMovRaxImm64(code, continuationAddress);
        code.AddRange([0xFF, 0xE0]); // jmp rax
        return code.ToArray();
    }

    private static byte[] BuildSecondTrampoline(
        ulong savedArrayAddress,
        ReadOnlySpan<byte> replayedInstructions,
        ulong continuationAddress)
    {
        var code = new List<byte>(48);
        AppendMovRaxImm64(code, savedArrayAddress);
        code.AddRange([0x48, 0x8B, 0x08]);       // mov rcx, [rax]
        code.AddRange([0x48, 0x89, 0x4D, 0x30]); // mov [rbp+30], rcx
        code.AddRange([0x48, 0x8B, 0x48, 0x08]); // mov rcx, [rax+8]
        code.AddRange([0x48, 0x89, 0x4D, 0x38]); // mov [rbp+38], rcx
        code.AddRange(replayedInstructions.ToArray());
        AppendMovRaxImm64(code, continuationAddress);
        code.AddRange([0xFF, 0xE0]); // jmp rax
        return code.ToArray();
    }

    private static void AppendMovRaxImm64(List<byte> code, ulong value)
    {
        code.AddRange([0x48, 0xB8]);
        Span<byte> encoded = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(encoded, value);
        code.AddRange(encoded.ToArray());
    }

    private static void PatchHook(nint process, nint hookAddress, nint trampolineAddress)
    {
        long displacement = trampolineAddress - hookAddress - 5;
        if (displacement is < Int32.MinValue or > Int32.MaxValue)
        {
            throw new InvalidOperationException("The remote trampoline is outside rel32 range.");
        }

        byte[] jump =
        [
            0xE9,
            .. BitConverter.GetBytes(checked((int)displacement))
        ];
        if (!InjectionNativeMethods.VirtualProtectEx(
                process,
                hookAddress,
                checked((nuint)jump.Length),
                InjectionNativeMethods.PageExecuteReadWrite,
                out uint oldProtection))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "VirtualProtectEx failed.");
        }

        try
        {
            WriteBytes(process, hookAddress, jump);
            if (!InjectionNativeMethods.FlushInstructionCache(
                    process,
                    hookAddress,
                    checked((nuint)jump.Length)))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Failed to flush the hook instruction cache.");
            }
        }
        finally
        {
            if (!InjectionNativeMethods.VirtualProtectEx(
                    process,
                    hookAddress,
                    checked((nuint)jump.Length),
                    oldProtection,
                    out _))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Failed to restore the hook page protection.");
            }
        }
    }

    private static void RestoreHook(nint process, nint hookAddress, byte[] expectedBytes)
    {
        PatchProtectionScope? scope = null;
        try
        {
            scope = PatchProtectionScope.Enter(process, hookAddress, 5);
            WriteBytes(process, hookAddress, expectedBytes.AsSpan(0, 5).ToArray());
            InjectionNativeMethods.FlushInstructionCache(process, hookAddress, 5);
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private static void RestoreHookSafely(
        nint process,
        nint hookAddress,
        byte[] expectedBytes)
    {
        try
        {
            RestoreHook(process, hookAddress, expectedBytes);
        }
        catch (Win32Exception)
        {
            // The caller will terminate the suspended child. The original
            // installation exception remains the actionable failure.
        }
    }

    private static byte[] ReadBytes(nint process, nint address, int size)
    {
        byte[] buffer = new byte[size];
        if (!InjectionNativeMethods.ReadProcessMemory(
                process,
                address,
                buffer,
                checked((nuint)size),
                out nuint bytesRead) ||
            bytesRead != checked((nuint)size))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ReadProcessMemory failed.");
        }
        return buffer;
    }

    private static void WriteBytes(nint process, nint address, byte[] bytes)
    {
        if (!InjectionNativeMethods.WriteProcessMemory(
                process,
                address,
                bytes,
                checked((nuint)bytes.Length),
                out nuint bytesWritten) ||
            bytesWritten != checked((nuint)bytes.Length))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WriteProcessMemory failed.");
        }
    }

    private static nint AddRva(ulong baseAddress, ulong rva)
    {
        ulong address = checked(baseAddress + rva);
        if (address > (ulong)nint.MaxValue)
        {
            throw new OverflowException("The remote address is outside nint range.");
        }
        return checked((nint)address);
    }

    private static int Align(int value, int alignment) =>
        checked((value + alignment - 1) / alignment * alignment);

    internal sealed record HookManifest(
        string Sha256Hex,
        long FileLength,
        ulong FirstHookRva,
        byte[] FirstExpectedBytes,
        int FirstReplayedLength,
        ulong FirstContinuationRva,
        ulong SecondHookRva,
        byte[] SecondExpectedBytes,
        int SecondReplayedLength,
        ulong SecondContinuationRva);

    private sealed class PatchProtectionScope : IDisposable
    {
        private readonly nint _process;
        private readonly nint _address;
        private readonly uint _oldProtection;
        private readonly nuint _size;

        private PatchProtectionScope(
            nint process,
            nint address,
            nuint size,
            uint oldProtection)
        {
            _process = process;
            _address = address;
            _size = size;
            _oldProtection = oldProtection;
        }

        internal static PatchProtectionScope Enter(
            nint process,
            nint address,
            int size)
        {
            nuint nativeSize = checked((nuint)size);
            if (!InjectionNativeMethods.VirtualProtectEx(
                    process,
                    address,
                    nativeSize,
                    InjectionNativeMethods.PageExecuteReadWrite,
                    out uint oldProtection))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "VirtualProtectEx failed.");
            }
            return new PatchProtectionScope(
                process,
                address,
                nativeSize,
                oldProtection);
        }

        public void Dispose()
        {
            if (!InjectionNativeMethods.VirtualProtectEx(
                    _process,
                    _address,
                    _size,
                    _oldProtection,
                    out _))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Failed to restore page protection.");
            }
        }
    }
}
