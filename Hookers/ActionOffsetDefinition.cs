using System;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using ActionRow = Lumina.Excel.Sheets.Action;

namespace ActionTimelineReplacement.Hookers;

public sealed record ActionOffsetDefinition
{
    private readonly Func<short, ReadOnlyMemory<byte>> _lookup;
    private readonly Func<ActionRow, uint> _getDefault;
    public short Max { get; }

    private ActionOffsetDefinition(Func<ActionRow, uint> getDefault,
        Func<short, ReadOnlyMemory<byte>> lookup, short max)
    {
        _getDefault = getDefault;
        _lookup = lookup;
        Max = max;
    }

    private static ActionOffsetDefinition Create<T>(Func<ActionRow, uint> getDefault, Func<T, ReadOnlySeString> lookup,
        string prefix, string extension) where T : struct, IExcelRow<T>
    {
        return new(getDefault, key =>
            {
                var str = lookup(Service.DataManager.GetExcelSheet<T>()[(ushort)key]);
                if (str.IsEmpty)
                {
                    return str;
                }

                return prefix + str + extension;
            },
            (short)(Service.DataManager.GetExcelSheet<T>().Count - 1));
    }

    internal short GetDefaultValue(ActionRow action) => unchecked((short)_getDefault(action));

    internal short GetDefaultValue(uint actionId) =>
        Service.DataManager.GetExcelSheet<ActionRow>().TryGetRow(actionId, out var action)
            ? GetDefaultValue(action)
            : (short)0;

    public ReadOnlyMemory<byte> LookUp(short key)
    {
        if (key < 0 || key >= Max)
        {
            return new ReadOnlyMemory<byte>();
        }

        return _lookup(key);
    }

    public static ActionOffsetDefinition CastVfx { get; } = Create<ActionCastVFX>(
        static action => action.VFX.RowId,
        static data => data.VFX.Value.Location, "vfx/common/eff/", ".avfx");

    public static ActionOffsetDefinition AnimationStart { get; } = Create<ActionCastTimeline>(
        static action => action.AnimationStart.RowId,
        static data => data.Name.Value.Key, "chara/action/", ".tmb");

    public static ActionOffsetDefinition AnimationEnd { get; } = Create<ActionTimeline>(
        static action => action.AnimationEnd.RowId,
        static data => data.Key, "chara/action/", ".tmb");

    public static ActionOffsetDefinition ActionTimelineHit { get; } = Create<ActionTimeline>(
        static action => action.ActionTimelineHit.RowId,
        static data => data.Key, "chara/action/", ".tmb");
}
