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
    ImmediateHitTimeline,
    DelayedHitTimeline,
}

/// <summary>Substitutes the selected resource in native presentation code.</summary>
internal sealed unsafe class VisualSelectionHooks : IDisposable
{
    private enum Destination
    {
        R15d,
        Eax,
        EcxAndZeroFlag,
        Edx,
        SignedEsi,
        ZeroFlag,
        DelayedHitStackSlot,
    }

    private readonly record struct Site(int Offset, string Instructions, VisualResource Resource, Destination Output)
    {
        public byte[] Original { get; } = Convert.FromHexString(Instructions);
    }

    // Each window is the shortest complete sequence of at least seven bytes that
    // includes the resource selection. These windows have no branches or RIP-relative operands.
    private static readonly Site[] Sites =
    [
        new(0x8BCDFD, "488B4B08440FB67824", VisualResource.CastTimeline, Destination.R15d),
        new(0x8CD4C7, "0FB74E0A6685C9", VisualResource.CastVfx, Destination.EcxAndZeroFlag),
        new(0x8CD526, "488B4B200FB7460A", VisualResource.CastVfx, Destination.Eax),
        new(0x90C606, "41F6473C020FBF7020", VisualResource.ReleaseTimeline, Destination.SignedEsi),
        new(0x902ECE, "458D67016645397D20", VisualResource.ActionEffectReleaseTimeline, Destination.ZeroFlag),
        new(0x903015, "8855E0410FB75520", VisualResource.ActionEffectReleaseTimeline, Destination.Edx),
        new(0x9034A4, "410FB75520B96F010000", VisualResource.ActionEffectReleaseTimeline, Destination.Edx),
        new(0x902E46, "448BCB0FB7500C", VisualResource.ImmediateHitTimeline, Destination.Edx),
        new(0x903179, "448BCB0FB7500C", VisualResource.ImmediateHitTimeline, Destination.Edx),
        new(0xB2C65A, "450FB77D0C498BCE", VisualResource.DelayedHitTimeline, Destination.R15d),
        new(0xB2C691, "410FB7450C6689442450", VisualResource.DelayedHitTimeline, Destination.DelayedHitStackSlot),
    ];

    private sealed class InstalledSite(nint address, byte[] original, AsmHook hook)
    {
        public nint Address { get; } = address;
        public byte[] Original { get; } = original;
        public AsmHook Hook { get; } = hook;
        public byte[]? Patched { get; set; }
    }

    private readonly List<InstalledSite> _hooks = [];

    internal VisualSelectionHooks(ISigScanner scanner, delegate* unmanaged<VisualResource, int> select)
    {
        var module = scanner.Module;
        var textStart = scanner.TextSectionOffset;
        var textEnd = textStart + scanner.TextSectionSize;
        foreach (var site in Sites)
        {
            var expected = site.Original;
            if (site.Offset < textStart || site.Offset + expected.Length > textEnd ||
                !new ReadOnlySpan<byte>((void*)(module.BaseAddress + site.Offset), expected.Length).SequenceEqual(expected))
            {
                throw new InvalidOperationException($"Client instructions differ at {site.Resource} (+0x{site.Offset:X}).");
            }
        }

        try
        {
            foreach (var site in Sites)
            {
                var address = module.BaseAddress + site.Offset;
                var hook = new AsmHook(address, BuildAssembly(site, (nuint)select),
                    $"ATR {site.Resource} (+0x{site.Offset:X})", AsmHookBehaviour.ExecuteAfter);
                _hooks.Add(new InstalledSite(address, site.Original, hook));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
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
                var instructions = new ReadOnlySpan<byte>((void*)site.Address, site.Original.Length);
                site.Patched = instructions.SequenceEqual(site.Original) ? null : instructions.ToArray();
            }
        }
    }

    private static byte[] BuildAssembly(Site site, nuint select)
    {
        // The client stack is 16-byte aligned at each site. Preserve flags, all
        // volatile integer registers, and XMM0–5 across the Windows x64 callback.
        const int callFrameSize = 0x80; // Windows x64 shadow space and six saved XMM registers.
        const int registerSize = sizeof(ulong);
        const int savedRdx = callFrameSize + 4 * registerSize; // R8 through R11 are closer to RSP.
        const int savedRcx = savedRdx + registerSize;
        const int savedRax = savedRcx + registerSize;
        const int savedFlags = savedRax + registerSize;
        const int delayedHitSlot = savedFlags + registerSize + 0x50; // Original RSP + 0x50.

        var asm = new Assembler(64);
        var restore = asm.CreateLabel();
        asm.pushfq();
        asm.push(rax);
        asm.push(rcx);
        asm.push(rdx);
        asm.push(r8);
        asm.push(r9);
        asm.push(r10);
        asm.push(r11);
        asm.sub(rsp, callFrameSize);
        asm.movdqu(__[rsp + 0x20], xmm0);
        asm.movdqu(__[rsp + 0x30], xmm1);
        asm.movdqu(__[rsp + 0x40], xmm2);
        asm.movdqu(__[rsp + 0x50], xmm3);
        asm.movdqu(__[rsp + 0x60], xmm4);
        asm.movdqu(__[rsp + 0x70], xmm5);
        asm.mov(ecx, (int)site.Resource);
        asm.mov(rax, (ulong)select);
        asm.call(rax);
        asm.test(eax, eax);
        asm.js(restore);
        asm.mov(eax, eax);

        switch (site.Output)
        {
            case Destination.R15d:
                asm.mov(r15d, eax);
                break;
            case Destination.Eax:
                asm.mov(__[rsp + savedRax], rax);
                break;
            case Destination.EcxAndZeroFlag:
                asm.mov(__[rsp + savedRcx], rax);
                goto case Destination.ZeroFlag;
            case Destination.Edx:
                asm.mov(__[rsp + savedRdx], rax);
                break;
            case Destination.SignedEsi:
                asm.movsx(esi, ax);
                break;
            case Destination.ZeroFlag:
                // Update ZF in the saved RFLAGS for the following native branch.
                asm.and(__qword_ptr[rsp + savedFlags], ~0x40);
                asm.test(eax, eax);
                asm.jnz(restore);
                asm.or(__qword_ptr[rsp + savedFlags], 0x40);
                break;
            case Destination.DelayedHitStackSlot:
                asm.mov(__[rsp + savedRax], rax);
                asm.mov(__[rsp + delayedHitSlot], ax);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(site));
        }

        asm.Label(ref restore);
        asm.movdqu(xmm5, __[rsp + 0x70]);
        asm.movdqu(xmm4, __[rsp + 0x60]);
        asm.movdqu(xmm3, __[rsp + 0x50]);
        asm.movdqu(xmm2, __[rsp + 0x40]);
        asm.movdqu(xmm1, __[rsp + 0x30]);
        asm.movdqu(xmm0, __[rsp + 0x20]);
        asm.add(rsp, callFrameSize);
        asm.pop(r11);
        asm.pop(r10);
        asm.pop(r9);
        asm.pop(r8);
        asm.pop(rdx);
        asm.pop(rcx);
        asm.pop(rax);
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

    private static void RestoreInstructions(InstalledSite site)
    {
        if (site.Patched is null)
        {
            return;
        }

        // AsmHook leaves a jump to its original-code trampoline after disposal.
        // Restore our instruction window so a reload starts from the client code.
        var instructions = new ReadOnlySpan<byte>((void*)site.Address, site.Original.Length);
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
