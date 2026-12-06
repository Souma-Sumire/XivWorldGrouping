using System.Windows.Forms;
using Advanced_Combat_Tracker;

namespace XivWorldGrouping
{
    public sealed class XivWorldGroupingPlugin : IActPluginV1
    {
        private PluginControl? _control;
        private Label? _statusLabel;

        public void InitPlugin(TabPage pluginScreenSpace, Label pluginStatusText)
        {
            _statusLabel = pluginStatusText;
            pluginScreenSpace.Text = "跨服界面大区分组";
            pluginStatusText.Text = "插件已加载";

            string? appData = null;
            try
            {
                appData = ActGlobals.oFormActMain?.AppDataFolder?.FullName;
            }
            catch
            {
            }
            PluginLogger.Initialize(appData);
            PluginLogger.Info($"插件初始化完成，日志目录: {PluginLogger.LogDirectory}");

            _control = new PluginControl();
            pluginScreenSpace.Controls.Add(_control);
        }

        public void DeInitPlugin()
        {
            PluginLogger.Info("插件开始卸载");
            if (_control != null)
            {
                _control.StopPolling();
                _control.Dispose();
                _control = null;
            }

            if (_statusLabel != null && !_statusLabel.IsDisposed)
            {
                _statusLabel.Text = "插件已卸载";
            }

            PluginLogger.Info("插件已卸载");
            PluginLogger.Shutdown();
        }
    }
}
