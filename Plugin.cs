using System;
using System.Collections.Immutable;
using ActionTimelineReplacement.Hookers;
using ActionTimelineReplacement.Models;
using ActionTimelineReplacement.Windows;
using Dalamud.Plugin;

namespace ActionTimelineReplacement;

public sealed class Plugin : IDalamudPlugin
{
    private readonly ImmutableArray<IDisposable> _disposables;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        pluginInterface.Create<Service>();

        Service.Model = pluginInterface.GetPluginConfig() as MainModel ?? new MainModel();

        _disposables = [Service.Model, new WindowManager()];
        try
        {
            var visuals = Service.Framework.RunOnFrameworkThread(() => new LocalActionVisualHooks()).GetAwaiter().GetResult();
            _disposables = _disposables.Add(visuals);
        }
        catch (Exception exception)
        {
            Service.Log.Error(exception, "Could not install local action visual hooks.");
        }
    }

    public void Dispose()
    {
        for (var i = _disposables.Length - 1; i >= 0; i--)
        {
            _disposables[i].Dispose();
        }
    }
}
