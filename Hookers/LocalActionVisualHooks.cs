using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace ActionTimelineReplacement.Hookers;

internal sealed unsafe class LocalActionVisualHooks : IDisposable
{
    private const string SupportedGameVersion = "2026.11.03.0000.0000";

    // Signatures for entry points pending ClientStructs bindings. Their callers
    // were checked against this version's ffxiv_dx11.exe.
    private const string CastVisualSignature =
        "40 55 53 56 57 41 54 48 8D 6C 24 C9 48 81 EC B0 00 00 00 48 8B D9 45 33 E4 48 8B 49 08";
    private const string ReleaseVisualSignature =
        "44 89 4C 24 20 44 89 44 24 18 89 54 24 10 55 53 57 41 55 41 56 48 8D AC 24 70 FF FF FF";
    private const string DelayedHitSignature =
        "81 F9 32 03 00 00 0F 87 ?? ?? ?? ?? 4C 8B DC 55 41 54 48 8D 6C 24 88 48 81 EC 78 01 00 00";

    private delegate void UpdateCastVisual(TimelineContainer* timeline);
    private delegate void PlayReleaseVisual(Character* caster, uint actionType, uint actionId, uint spellId,
        GameObjectId targetId, Vector3* position, float timing, ushort sequence, uint variation, uint ballistaId);
    private delegate void ResolveDelayedHit(uint objectIndex, nint unused, uint sequence);

    private enum VisualStage
    {
        None,
        Cast,
        Release,
        ActionEffect,
        DelayedHit,
    }

    private readonly record struct VisualOverrides(
        VisualStage Stage,
        ushort? CastTimeline = null,
        ushort? CastVfx = null,
        ushort? ReleaseTimeline = null,
        ushort? HitTimeline = null)
    {
        public int Select(VisualResource resource)
        {
            ushort? replacement = (Stage, resource) switch
            {
                (VisualStage.Cast, VisualResource.CastTimeline) => CastTimeline,
                (VisualStage.Cast, VisualResource.CastVfx) => CastVfx,
                (VisualStage.Release, VisualResource.ReleaseTimeline) => ReleaseTimeline,
                (VisualStage.ActionEffect, VisualResource.ActionEffectReleaseTimeline) => ReleaseTimeline,
                (VisualStage.ActionEffect, VisualResource.ImmediateHitTimeline) => HitTimeline,
                (VisualStage.DelayedHit, VisualResource.DelayedHitTimeline) => HitTimeline,
                _ => null,
            };
            return replacement.HasValue ? replacement.Value : -1;
        }
    }

    [ThreadStatic]
    private static VisualOverrides _active;

    private readonly ref struct VisualScope
    {
        private readonly VisualOverrides _previous;

        public VisualScope(VisualOverrides current)
        {
            _previous = _active;
            _active = current;
        }

        public void Dispose() => _active = _previous;
    }

    private readonly List<IDisposable> _hooks = [];
    private readonly Hook<UpdateCastVisual> _castVisual;
    private readonly Hook<PlayReleaseVisual> _releaseVisual;
    private readonly Hook<ActionEffectHandler.Delegates.Receive> _actionEffect;
    private readonly Hook<ResolveDelayedHit> _delayedHit;

    public LocalActionVisualHooks()
    {
        var framework = Framework.Instance();
        if (framework == null || framework->GameVersionString != SupportedGameVersion)
        {
            throw new NotSupportedException($"Native action visual hooks are verified for {SupportedGameVersion}.");
        }

        // Resolve client bindings and initialize the sheet definitions before enabling callbacks.
        _ = Control.GetLocalPlayer();
        if (ActionManager.MemberFunctionPointers.GetSpellIdForAction == null)
        {
            throw new InvalidOperationException("Could not resolve GetSpellIdForAction.");
        }

        _ = ActionOffsetDefinition.AnimationStart;

        try
        {
            _castVisual = CreateHook<UpdateCastVisual>(Service.Scanner.ScanText(CastVisualSignature), UpdateCastVisualDetour);
            _releaseVisual = CreateHook<PlayReleaseVisual>(Service.Scanner.ScanText(ReleaseVisualSignature), PlayReleaseVisualDetour);
            _actionEffect = CreateHook<ActionEffectHandler.Delegates.Receive>(
                (nint)ActionEffectHandler.MemberFunctionPointers.Receive, ReceiveActionEffectDetour);
            _delayedHit = CreateHook<ResolveDelayedHit>(Service.Scanner.ScanText(DelayedHitSignature), ResolveDelayedHitDetour);

            var selection = new VisualSelectionHooks(Service.Scanner, &SelectVisualResource);
            _hooks.Add(selection);

            _castVisual.Enable();
            _releaseVisual.Enable();
            _actionEffect.Enable();
            _delayedHit.Enable();
            selection.Enable();
            Service.Log.Information("Installed local action visual hooks.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private Hook<T> CreateHook<T>(nint address, T detour) where T : Delegate
    {
        if (address == 0)
        {
            throw new InvalidOperationException($"Could not resolve {typeof(T).Name}.");
        }

        var hook = Service.Interop.HookFromAddress(address, detour);
        _hooks.Add(hook);
        return hook;
    }

    private static bool IsLocalPlayer(Character* caster) =>
        caster != null && caster == (Character*)Control.GetLocalPlayer();

    [UnmanagedCallersOnly]
    private static int SelectVisualResource(VisualResource resource) => _active.Select(resource);

    private void UpdateCastVisualDetour(TimelineContainer* timeline)
    {
        using var clear = new VisualScope(default);
        var caster = timeline->OwnerObject;
        var info = IsLocalPlayer(caster) ? caster->GetCastInfo() : null;
        var cast = info != null && info->IsCasting
            ? caster->VirtualTable->GetCastInfo2(caster)
            : null;

        var visual = default(VisualOverrides);
        if (cast != null)
        {
            var spellId = ActionManager.GetSpellIdForAction((ActionType)cast->ActionType, cast->ActionId);
            var start = ActionOffsetAction.GetReplacement(spellId, ActionOffsetDefinition.AnimationStart);
            visual = new VisualOverrides(VisualStage.Cast,
                CastTimeline: start is <= byte.MaxValue ? start : null,
                CastVfx: ActionOffsetAction.GetReplacement(spellId, ActionOffsetDefinition.CastVfx));
        }

        using var scope = new VisualScope(visual);
        _castVisual.Original(timeline);
    }

    private void PlayReleaseVisualDetour(Character* caster, uint actionType, uint actionId, uint spellId,
        GameObjectId targetId, Vector3* position, float timing, ushort sequence, uint variation, uint ballistaId)
    {
        var visual = IsLocalPlayer(caster)
            ? new VisualOverrides(VisualStage.Release,
                ReleaseTimeline: ActionOffsetAction.GetReplacement(spellId, ActionOffsetDefinition.AnimationEnd))
            : default;

        using var scope = new VisualScope(visual);
        _releaseVisual.Original(caster, actionType, actionId, spellId, targetId, position, timing,
            sequence, variation, ballistaId);
    }

    private void ReceiveActionEffectDetour(uint casterEntityId, Character* caster, Vector3* targetPosition,
        ActionEffectHandler.Header* header, ActionEffectHandler.TargetEffects* effects, GameObjectId* targets)
    {
        var visual = default(VisualOverrides);
        if (header != null && IsLocalPlayer(caster) && caster->EntityId == casterEntityId)
        {
            var spellId = header->SpellId;
            visual = new VisualOverrides(VisualStage.ActionEffect,
                ReleaseTimeline: ActionOffsetAction.GetReplacement(spellId, ActionOffsetDefinition.AnimationEnd),
                HitTimeline: ActionOffsetAction.GetReplacement(spellId, ActionOffsetDefinition.ActionTimelineHit));
        }

        // A nested result installs its own scope, including an empty scope for a
        // teammate's action with the same spell and target.
        using var scope = new VisualScope(visual);
        _actionEffect.Original(casterEntityId, caster, targetPosition, header, effects, targets);
    }

    private void ResolveDelayedHitDetour(uint objectIndex, nint unused, uint sequence)
    {
        var local = (Character*)Control.GetLocalPlayer();
        var cast = local != null && local->ObjectIndex == objectIndex
            ? local->VirtualTable->GetCastInfo2(local)
            : null;

        var visual = default(VisualOverrides);
        if (cast != null && sequence != 0 && (ushort)cast->ResponseSourceSequence == sequence)
        {
            visual = new VisualOverrides(VisualStage.DelayedHit,
                HitTimeline: ActionOffsetAction.GetReplacement(cast->ResponseSpellId, ActionOffsetDefinition.ActionTimelineHit));
        }

        using var scope = new VisualScope(visual);
        _delayedHit.Original(objectIndex, unused, sequence);
    }

    public void Dispose() => Service.Framework.RunOnFrameworkThread(DisposeHooks).GetAwaiter().GetResult();

    private void DisposeHooks()
    {
        for (var i = _hooks.Count - 1; i >= 0; i--)
        {
            _hooks[i].Dispose();
        }

        _hooks.Clear();
    }
}
