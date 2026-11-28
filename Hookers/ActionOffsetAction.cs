using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ActionTimelineReplacement.Models;

namespace ActionTimelineReplacement.Hookers;

public sealed class ActionOffsetAction
{
    private static readonly ConcurrentDictionary<(uint, ActionOffsetDefinition), ActionOffsetAction> Actions = new();

    private readonly uint _actionId;
    private readonly List<ActionOffsetModel> _models = [];
    private int _replacement = -1;

    public ActionOffsetDefinition Definition { get; }
    public short DefaultValue => Definition.GetDefaultValue(_actionId);

    private ActionOffsetAction(uint actionId, ActionOffsetDefinition definition)
    {
        _actionId = actionId;
        Definition = definition;
    }

    public static ActionOffsetAction GetOrCreate(ActionOffsetDefinition definition, uint actionId) =>
        Actions.GetOrAdd((actionId, definition), static key => new ActionOffsetAction(key.Item1, key.Item2));

    internal static ushort? GetReplacement(uint actionId, ActionOffsetDefinition definition)
    {
        if (!Actions.TryGetValue((actionId, definition), out var action))
        {
            return null;
        }

        var value = Volatile.Read(ref action._replacement);
        return value < 0 ? null : (ushort)value;
    }

    public void RegisterModel(ActionOffsetModel model)
    {
        _models.Add(model);
        UpdateReplacement();
    }

    public void UnregisterModel(ActionOffsetModel model)
    {
        if (_models.Remove(model))
        {
            UpdateReplacement();
        }
    }

    public void UpdateReplacement()
    {
        var active = _models.Where(model => model.Enable).MaxBy(model => model.Priority);
        Volatile.Write(ref _replacement, active is null ? -1 : unchecked((ushort)active.Value));
    }
}
