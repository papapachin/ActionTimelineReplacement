using System;
using System.Linq;
using ActionTimelineReplacement.Hookers;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace ActionTimelineReplacement.Models;

public sealed class ActionOffsetModel :
    BaseModel<short>,
    IDisposable
{
    private readonly ActionOffsetAction _action;
    private readonly IntModel _priority;
    private readonly BoolModel[] _enable;

    public ActionOffsetModel(short data,
        ActionOffsetAction action,
        IntModel priority,
        BoolModel[] enable) : base(data)
    {
        _action = action;
        _priority = priority;
        _enable = enable;

        priority.OnChanged += Changed;
        foreach (var boolModel in _enable)
        {
            boolModel.OnChanged += Changed;
        }

        _action.RegisterModel(this);
    }

    public int Priority => _priority.Value;
    public bool Enable => _enable.All(i => i.Value);

    public override void Changed()
    {
        _action.UpdateReplacement();
    }

    protected override bool DrawImplementation()
    {
        var result = false;
        ImGui.SetNextItemWidth(60 * ImGuiHelpers.GlobalScale);
        if (ImGui.DragShort(string.Empty, ref Data, vMax: _action.Definition.Max))
        {
            result = true;
        }

        if (ImGui.IsItemHovered())
        {
            var text = _action.Definition.LookUp(Data);
            ImGui.SetTooltip(text.IsEmpty ? "Null" : text);
            if (!text.IsEmpty)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                {
                    ImGui.SetClipboardText(text);
                }
            }
        }

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(FontAwesomeIcon.Reply.ToIconString()))
            {
                result = true;
                Data = _action.DefaultValue;
            }
        }

        return result;
    }

    public void Dispose()
    {
        _priority.OnChanged -= Changed;
        foreach (var boolModel in _enable)
        {
            boolModel.OnChanged -= Changed;
        }

        _action.UnregisterModel(this);
    }
}
