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
    private const string PlayTimelineSignature =
        "40 53 55 56 57 41 56 41 57 48 83 EC 68 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 44 24 58 0F B7 DA 41 0F B6 F1";
    private const string DelayedHitSignature =
        "81 F9 32 03 00 00 0F 87 ?? ?? ?? ?? 4C 8B DC 55 41 54 48 8D 6C 24 88 48 81 EC 78 01 00 00";
    private const string DispatchHitSignature =
        "48 89 5C 24 18 55 56 57 48 83 EC 50 0F B7 DA 48 8B E9 8B CB 41 8B F1 49 8B F8 E8 ?? ?? ?? ?? 48 8B 8D";

    private delegate void UpdateCastVisual(TimelineContainer* timeline);
    private delegate void PlayReleaseVisual(Character* caster, uint actionType, uint actionId, uint spellId,
        GameObjectId targetId, Vector3* position, float timing, ushort sequence, uint variation, uint ballistaId);
    private delegate byte PlayTimeline(TimelineContainer* timeline, ushort timelineId, void* playback, byte flags);
    private delegate void ResolveDelayedHit(uint objectIndex, nint unused, uint sequence);
    private delegate void DispatchHitTimeline(ActionTimelineSequencer* sequencer, ushort timelineId,
        uint* targetIndices, uint targetCount, void* playback);

    private readonly record struct VisualOverrides(
        ushort? CastTimeline = null,
        ushort? CastVfx = null,
        ushort? ReleaseTimeline = null,
        (nint Timeline, ushort Id)? ActionEffectRelease = null,
        (nint Sequencer, ushort TimelineId)? Hit = null,
        bool ActionEffectReleasePending = false)
    {
        public int Select(VisualResource resource)
        {
            ushort? replacement = resource switch
            {
                VisualResource.CastTimeline => CastTimeline,
                VisualResource.CastVfx => CastVfx,
                VisualResource.ReleaseTimeline => ReleaseTimeline,
                VisualResource.ActionEffectReleaseTimeline or VisualResource.ActionEffectReleaseGate => ActionEffectRelease?.Id,
                _ => null,
            };
            return replacement.HasValue ? replacement.Value : -1;
        }

        public ushort SelectHit(nint sequencer, ushort timelineId) =>
            Hit is { } hit && hit.Sequencer == sequencer ? hit.TimelineId : timelineId;
    }

    [ThreadStatic]
    private static VisualOverrides _active;

    // Every detour gets its own scope, even when it has no replacements. A
    // nested teammate action then uses the original resources.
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
    private readonly Hook<PlayTimeline> _playTimeline;
    private readonly Hook<ActionEffectHandler.Delegates.Receive> _actionEffect;
    private readonly Hook<ResolveDelayedHit> _delayedHit;
    private readonly Hook<DispatchHitTimeline> _dispatchHit;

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

        var receive = ActionEffectHandler.MemberFunctionPointers.Receive;
        if (receive == null)
        {
            throw new InvalidOperationException("Could not resolve ActionEffectHandler.Receive.");
        }

        _ = ActionOffsetDefinition.AnimationStart;

        try
        {
            var interop = Service.Interop;
            _castVisual = TrackHook(interop.HookFromSignature<UpdateCastVisual>(CastVisualSignature, UpdateCastVisualDetour));
            _releaseVisual = TrackHook(interop.HookFromSignature<PlayReleaseVisual>(ReleaseVisualSignature, PlayReleaseVisualDetour));
            _playTimeline = TrackHook(interop.HookFromSignature<PlayTimeline>(PlayTimelineSignature, PlayTimelineDetour));
            _actionEffect = TrackHook(interop.HookFromAddress<ActionEffectHandler.Delegates.Receive>(
                (nint)receive, ReceiveActionEffectDetour));
            _delayedHit = TrackHook(interop.HookFromSignature<ResolveDelayedHit>(DelayedHitSignature, ResolveDelayedHitDetour));
            _dispatchHit = TrackHook(interop.HookFromSignature<DispatchHitTimeline>(DispatchHitSignature, DispatchHitDetour));

            var selection = new VisualSelectionHooks(Service.Scanner, &SelectVisualResource);
            _hooks.Add(selection);

            _castVisual.Enable();
            _releaseVisual.Enable();
            _playTimeline.Enable();
            _actionEffect.Enable();
            _delayedHit.Enable();
            _dispatchHit.Enable();
            selection.Enable();
            Service.Log.Information("Installed local action visual hooks.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private Hook<T> TrackHook<T>(Hook<T> hook) where T : Delegate
    {
        _hooks.Add(hook);
        return hook;
    }

    private static bool IsLocalPlayer(Character* caster) =>
        caster != null && caster == (Character*)Control.GetLocalPlayer();

    private static (nint Sequencer, ushort TimelineId)? GetHitOverride(Character* caster, uint spellId) =>
        ActionOffsetAction.GetReplacement(spellId, ActionOffsetDefinition.ActionTimelineHit) is { } id
            ? ((nint)(&caster->Timeline.TimelineSequencer), id)
            : null;

    [UnmanagedCallersOnly]
    private static int SelectVisualResource(VisualResource resource)
    {
        var id = _active.Select(resource);
        // A nonzero replacement opens the native release branch and arms its playback.
        if (resource == VisualResource.ActionEffectReleaseGate && id > 0)
        {
            _active = _active with { ActionEffectReleasePending = true };
        }

        return id;
    }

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
            visual = new VisualOverrides(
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
            ? new VisualOverrides(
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
            var release = ActionOffsetAction.GetReplacement(spellId, ActionOffsetDefinition.AnimationEnd);
            visual = new VisualOverrides(
                ActionEffectRelease: release is { } id ? ((nint)(&caster->Timeline), id) : null,
                Hit: GetHitOverride(caster, spellId));
        }

        using var scope = new VisualScope(visual);
        _actionEffect.Original(casterEntityId, caster, targetPosition, header, effects, targets);
    }

    private byte PlayTimelineDetour(TimelineContainer* timeline, ushort timelineId, void* playback, byte flags)
    {
        // Consume the marker only on the playback call reached through the release gate.
        if (_active.ActionEffectReleasePending && _active.ActionEffectRelease is { } release
            && release.Timeline == (nint)timeline && playback != null && flags == 0)
        {
            _active = _active with { ActionEffectReleasePending = false };
            timelineId = release.Id;
        }

        return _playTimeline.Original(timeline, timelineId, playback, flags);
    }

    private void ResolveDelayedHitDetour(uint objectIndex, nint unused, uint sequence)
    {
        var local = (Character*)Control.GetLocalPlayer();
        // The native delayed-hit override is exclusive to BattleNpc pets.
        var cast = local != null && local->ObjectIndex == objectIndex
            && (local->GetObjectKind() != ObjectKind.BattleNpc || local->BattleNpcSubKind != BattleNpcSubKind.Pet)
            ? local->VirtualTable->GetCastInfo2(local)
            : null;
        var visual = cast != null && sequence != 0 && (ushort)cast->ResponseSourceSequence == sequence
            ? new VisualOverrides(Hit: GetHitOverride(local, cast->ResponseSpellId))
            : default;

        using var scope = new VisualScope(visual);
        _delayedHit.Original(objectIndex, unused, sequence);
    }

    private void DispatchHitDetour(ActionTimelineSequencer* sequencer, ushort timelineId,
        uint* targetIndices, uint targetCount, void* playback)
    {
        _dispatchHit.Original(sequencer, _active.SelectHit((nint)sequencer, timelineId),
            targetIndices, targetCount, playback);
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
