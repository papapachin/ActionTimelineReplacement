using System;
using System.Collections.Generic;
using System.IO;
using Dalamud.Hooking;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using Iced.Intel;
using static Iced.Intel.AssemblerRegisters;

namespace ActionTimelineReplacement.Hookers;

internal enum VisualResource
{
    CastTimeline,
    CastVfx,
    ReleaseTimeline,
    ActionEffectReleaseTimeline,
    ActionEffectReleaseGate,
}

/// <summary>Substitutes the selected resource in native presentation code.</summary>
internal sealed unsafe class VisualSelectionHooks : IDisposable
{
    // The client selects these values inline, inside the presentation routines.
    // Each signature starts with the two instructions replayed by Dalamud.
    private static readonly (string Pattern, VisualResource Resource)[] Signatures =
    [
        // Select the cast row before the client reads its timeline and attached VFX.
        ("48 8B 4B 08 44 0F B6 78 24", VisualResource.CastTimeline),
        // Open the cast VFX creation branch for a nonzero ID, then tag the created effect.
        ("0F B7 4E 0A 66 85 C9 74 ?? E8 ?? ?? ?? ?? 48 8B F8 48 85 C0", VisualResource.CastVfx),
        ("48 8B 4B 20 0F B7 46 0A", VisualResource.CastVfx),
        // Select the release ID before the client's normal and special playback checks.
        ("41 F6 47 3C 02 0F BF 70 20", VisualResource.ReleaseTimeline),
        ("45 8D 67 01 66 45 39 7D 20", VisualResource.ActionEffectReleaseGate),
        ("41 0F B7 55 20 B9 6F 01 00 00", VisualResource.ActionEffectReleaseTimeline),
    ];

    private readonly record struct ResolvedSelection(
        nint Address, VisualResource Resource, byte[] Original, Instruction First, Instruction Last);

    private sealed record InstalledHook(nint Address, byte[] Original, AsmHook Hook)
    {
        public byte[]? Patched { get; set; }
    }

    private static readonly AssemblerRegister64[] VolatileRegisters = [rax, rcx, rdx, r8, r9, r10, r11];
    private static readonly AssemblerRegisterXMM[] VolatileXmmRegisters = [xmm0, xmm1, xmm2, xmm3, xmm4, xmm5];
    private readonly List<InstalledHook> _hooks = [];

    internal VisualSelectionHooks(ISigScanner scanner, delegate* unmanaged<VisualResource, int> select)
    {
        var selections = ResolveSelections(scanner);
        try
        {
            foreach (var selection in selections)
            {
                var hook = new AsmHook(selection.Address, BuildAssembly(selection, (nuint)select),
                    $"ATR {selection.Resource} (0x{selection.Address:X})", AsmHookBehaviour.ExecuteAfter);
                _hooks.Add(new InstalledHook(selection.Address, selection.Original, hook));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static List<ResolvedSelection> ResolveSelections(ISigScanner scanner)
    {
        const int minHookLength = 7; // Dalamud's Reloaded.Hooks default.
        const int maxInstructionLength = 15; // x64 instruction limit.
        var selections = new List<ResolvedSelection>(Signatures.Length);
        var moduleBase = scanner.Module.BaseAddress;
        var textStart = moduleBase + scanner.TextSectionOffset;
        var textEnd = textStart + scanner.TextSectionSize;
        foreach (var (pattern, resource) in Signatures)
        {
            var matches = scanner.ScanAllText(pattern);
            if (matches.Length != 1)
            {
                throw new InvalidOperationException($"Expected one match for {pattern}, found {matches.Length}.");
            }

            var address = matches[0];
            if (address < textStart || address > textEnd - minHookLength)
            {
                throw new InvalidOperationException($"Invalid code address for {resource} (0x{address:X}).");
            }

            var searchAddress = scanner.SearchBase + (address - moduleBase);
            var bytes = MemoryHelper.ReadRaw(searchAddress, Math.Min(2 * maxInstructionLength, (int)(textEnd - address)));
            var decoder = Decoder.Create(64, bytes);
            var first = decoder.Decode();
            var last = decoder.Decode();
            if (first.IsInvalid || last.IsInvalid || first.Length >= minHookLength || last.NextIP < minHookLength)
            {
                throw new InvalidOperationException($"Expected two instructions at {resource} (0x{address:X}).");
            }

            var original = bytes[..(int)last.NextIP];
            if (!MemoryHelper.Cast<byte>(address, original.Length).SequenceEqual(original))
            {
                throw new InvalidOperationException($"Client instructions differ at {resource} (0x{address:X}).");
            }

            selections.Add(new ResolvedSelection(address, resource, original, first, last));
        }

        return selections;
    }

    public void Enable()
    {
        foreach (var site in _hooks)
        {
            try
            {
                site.Hook.Enable();
            }
            finally
            {
                var instructions = MemoryHelper.ReadRaw(site.Address, site.Original.Length);
                site.Patched = instructions.AsSpan().SequenceEqual(site.Original) ? null : instructions;
            }
        }
    }

    private static byte[] BuildAssembly(ResolvedSelection selection, nuint select)
    {
        // The stack at the hook is aligned for the Windows x64 callback.
        const int shadowSpace = 32;
        const int xmmSize = 16;
        const int zeroFlag = 1 << 6;
        var callFrameSize = shadowSpace + VolatileXmmRegisters.Length * xmmSize;
        var savedFlags = callFrameSize + VolatileRegisters.Length * sizeof(ulong);

        var asm = new Assembler(64);
        var restore = asm.CreateLabel();
        asm.pushfq();
        foreach (var register in VolatileRegisters)
            asm.push(register);
        asm.sub(rsp, callFrameSize);
        for (var i = 0; i < VolatileXmmRegisters.Length; i++)
            asm.movdqu(__[rsp + shadowSpace + i * xmmSize], VolatileXmmRegisters[i]);

        asm.mov(ecx, (int)selection.Resource);
        asm.mov(rax, (ulong)select);
        asm.call(rax);
        asm.test(eax, eax);
        asm.js(restore);
        asm.mov(eax, eax);

        var (first, last) = (selection.First, selection.Last);
        var load = first.Mnemonic is Mnemonic.Movzx or Mnemonic.Movsx ? first : last;
        switch (load.Code)
        {
            case Code.Movzx_r32_rm8 or Code.Movzx_r32_rm16 when load.Op1Kind == OpKind.Memory:
                var destination = new AssemblerRegister64(load.Op0Register.GetFullRegister());
                var saved = Array.IndexOf(VolatileRegisters, destination);
                if (saved >= 0)
                    asm.mov(__[rsp + savedFlags - (saved + 1) * sizeof(ulong)], rax);
                else
                    asm.mov(new AssemblerRegister32(load.Op0Register), eax);
                break;
            case Code.Movsx_r32_rm16 when load.Op0Register == Register.ESI && load.Op1Kind == OpKind.Memory:
                asm.movsx(esi, ax);
                break;
            // The release branch clears R15 before comparing the timeline ID.
            case Code.Cmp_rm16_r16 when load.Op0Kind == OpKind.Memory && load.Op1Register == Register.R15W:
                break;
            default:
                throw new InvalidOperationException($"Unsupported resource selection for {selection.Resource}.");
        }

        if (last.Code is Code.Test_rm16_r16 or Code.Cmp_rm16_r16)
        {
            asm.and(__qword_ptr[rsp + savedFlags], ~zeroFlag);
            asm.test(eax, eax);
            asm.jnz(restore);
            asm.or(__qword_ptr[rsp + savedFlags], zeroFlag);
        }

        asm.Label(ref restore);
        for (var i = VolatileXmmRegisters.Length - 1; i >= 0; i--)
            asm.movdqu(VolatileXmmRegisters[i], __[rsp + shadowSpace + i * xmmSize]);
        asm.add(rsp, callFrameSize);
        for (var i = VolatileRegisters.Length - 1; i >= 0; i--)
            asm.pop(VolatileRegisters[i]);
        asm.popfq();

        using var bytes = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(bytes), 0);
        return bytes.ToArray();
    }

    public void Dispose()
    {
        for (var i = _hooks.Count - 1; i >= 0; i--)
        {
            var site = _hooks[i];
            try
            {
                site.Hook.Dispose();
            }
            catch (Exception exception)
            {
                Service.Log.Error(exception, $"Could not disable action visual hook at 0x{site.Address:X}.");
            }

            try
            {
                RestoreInstructions(site);
            }
            catch (Exception exception)
            {
                Service.Log.Error(exception, $"Could not restore action visual instructions at 0x{site.Address:X}.");
            }
        }

        _hooks.Clear();
    }

    private static void RestoreInstructions(InstalledHook site)
    {
        if (site.Patched is null)
        {
            return;
        }

        // AsmHook leaves a jump to its original-code trampoline after disposal.
        // Restore our instruction window so a reload starts from the client code.
        var instructions = MemoryHelper.Cast<byte>(site.Address, site.Original.Length);
        if (!instructions.SequenceEqual(site.Patched))
        {
            return;
        }

        var protection = MemoryHelper.ChangePermission(site.Address, site.Original.Length, MemoryProtection.ExecuteReadWrite);
        try
        {
            MemoryHelper.WriteRaw(site.Address, site.Original);
        }
        finally
        {
            MemoryHelper.ChangePermission(site.Address, site.Original.Length, protection);
        }
    }
}
