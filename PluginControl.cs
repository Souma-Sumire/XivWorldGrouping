using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace XivWorldGrouping
{
    internal sealed class PluginControl : UserControl
    {
        private static readonly Color TextPrimary = Color.FromArgb(29, 29, 31);
        private static readonly Color TextSecondary = Color.FromArgb(110, 110, 115);
        private static readonly Color GreenText = Color.FromArgb(36, 138, 61);
        private static readonly Color GreenBg = Color.FromArgb(242, 251, 244);
        private static readonly Color OrangeText = Color.FromArgb(201, 52, 0);
        private static readonly Color OrangeBg = Color.FromArgb(255, 249, 242);
        private static readonly Color RedText = Color.FromArgb(215, 0, 21);
        private static readonly Color RedBg = Color.FromArgb(255, 245, 245);

        private readonly Label _statusLabel;
        private readonly Button _refreshButton;
        private readonly ListView _listView;
        private readonly Dictionary<byte, ListViewGroup> _dcGroups;
        private readonly Timer _pollTimer;
        private readonly SynchronizationContext? _uiSyncContext;
        private readonly Font _boldFont;
        private readonly Font _strikeoutFont;

        private bool _isBusy;
        private int _attachedPid;
        private ExdLoadHook? _loadHook;
        private Process? _watchedProcess;

        public PluginControl()
        {
            Dock = DockStyle.Fill;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
            _uiSyncContext = SynchronizationContext.Current;
            _boldFont = new Font(Font, FontStyle.Bold);
            _strikeoutFont = new Font(Font, FontStyle.Strikeout);
            Padding = new Padding(12);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            var headerPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0, 0, 0, 10)
            };

            _refreshButton = new Button
            {
                Text = "刷新",
                AutoSize = true,
                Padding = new Padding(10, 3, 10, 3),
                Margin = new Padding(0, 0, 12, 0)
            };
            _refreshButton.Click += async (_, _) => await InspectAsync();

            _statusLabel = new Label
            {
                AutoSize = true,
                ForeColor = TextSecondary,
                Margin = new Padding(0, 5, 0, 0),
                Text = "等待游戏启动..."
            };

            headerPanel.Controls.Add(_refreshButton);
            headerPanel.Controls.Add(_statusLabel);

            _listView = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                ShowGroups = true,
                AllowColumnReorder = false,
                OwnerDraw = true
            };
            _listView.DrawColumnHeader += (_, e) => e.DrawDefault = true;
            _listView.DrawItem += (_, _) => { };
            _listView.DrawSubItem += OnDrawListViewSubItem;
            _listView.Columns.Add("服务器", 140);
            _listView.Columns.Add("当前大区", 165);
            _listView.Columns.Add("状态", 180);

            _dcGroups = new Dictionary<byte, ListViewGroup>
            {
                [102] = new ListViewGroup("dc102", "莫古力"),
                [103] = new ListViewGroup("dc103", "猫小胖"),
                [104] = new ListViewGroup("dc104", "豆豆柴")
            };
            foreach (var group in _dcGroups.Values)
            {
                _listView.Groups.Add(group);
            }

            PopulateInitialRows();

            root.Controls.Add(headerPanel, 0, 0);
            root.Controls.Add(_listView, 0, 1);
            Controls.Add(root);

            _pollTimer = new Timer { Interval = 50 };
            _pollTimer.Tick += async (_, _) => await OnPollTickAsync();
            _pollTimer.Start();
        }

        public void StopPolling()
        {
            _pollTimer.Stop();
            _pollTimer.Dispose();
            DetachHook();
            _boldFont.Dispose();
            _strikeoutFont.Dispose();
        }

        private void DetachHook()
        {
            if (_watchedProcess != null)
            {
                _watchedProcess.Exited -= OnWatchedProcessExited;
                _watchedProcess.Dispose();
                _watchedProcess = null;
            }
            if (_loadHook != null)
            {
                _loadHook.Dispose();
                _loadHook = null;
            }
            _attachedPid = 0;
        }

        private void OnWatchedProcessExited(object? sender, EventArgs e)
        {
            if (IsDisposed)
            {
                return;
            }

            int exitedPid = (sender as Process)?.Id ?? 0;
            Action handleExit = () =>
            {
                if (IsDisposed)
                {
                    return;
                }
                if (exitedPid != 0 && _attachedPid != 0 && _attachedPid != exitedPid)
                {
                    return;
                }

                PluginLogger.Info($"检测到目标游戏进程已退出: PID={(_attachedPid != 0 ? _attachedPid : exitedPid)}");
                DetachHook();
                _statusLabel.ForeColor = TextSecondary;
                _statusLabel.Text = "等待游戏启动...";
                PopulateInitialRows();
                _pollTimer.Interval = 50;
                _pollTimer.Start();
            };

            if (_uiSyncContext != null)
            {
                _uiSyncContext.Post(_ => handleExit(), null);
            }
            else if (IsHandleCreated)
            {
                BeginInvoke(handleExit);
            }
        }

        private async Task OnPollTickAsync()
        {
            if (_isBusy)
            {
                return;
            }

            using var proc = FindGameProcess();
            if (proc == null)
            {
                if (_attachedPid != 0 || _loadHook != null)
                {
                    DetachHook();
                    _pollTimer.Interval = 50;
                    _statusLabel.ForeColor = TextSecondary;
                    _statusLabel.Text = "等待游戏启动...";
                    PopulateInitialRows();
                }
                return;
            }

            if (proc.Id != _attachedPid || _loadHook == null || !_loadHook.IsInstalled)
            {
                long detectDelayMs = -1;
                try
                {
                    detectDelayMs = Math.Max(0L, (long)(DateTime.Now - proc.StartTime).TotalMilliseconds);
                }
                catch (Exception ex)
                {
                    PluginLogger.Warn($"读取进程启动时间失败 PID={proc.Id}: {ex.Message}");
                }
                await AttachHookOnlyAsync(proc.Id, detectDelayMs);
            }
        }

        private async Task AttachHookOnlyAsync(int pid, long detectDelayMs)
        {
            if (_isBusy)
            {
                return;
            }

            SetBusy(true);
            try
            {
                if (_attachedPid != pid)
                {
                    DetachHook();
                    _attachedPid = pid;
                    PluginLogger.Info($"检测到游戏进程 PID={pid}, 进程检出延迟={detectDelayMs}ms");
                }

                var hook = new ExdLoadHook(
                    pid,
                    WorldPatchRules.DefaultRules,
                    result =>
                    {
                        if (IsHandleCreated && !IsDisposed)
                        {
                            BeginInvoke(new Action(() => ApplyResultToUi(result, fromHook: true)));
                        }
                    },
                    () =>
                    {
                        if (IsHandleCreated && !IsDisposed)
                        {
                            BeginInvoke(new Action(() =>
                            {
                                _statusLabel.ForeColor = RedText;
                                _statusLabel.Text = "拦截失败";
                            }));
                        }
                    });

                bool hookOk = await Task.Run(() => hook.TryInstall());

                if (hookOk)
                {
                    _loadHook = hook;
                    _statusLabel.ForeColor = GreenText;
                    _statusLabel.Text = "已挂载，等待游戏加载服务器列表...";
                    TryWatchProcessExit(pid);
                }
                else
                {
                    PluginLogger.Warn($"Hook 挂载失败: PID={pid}");
                    hook.Dispose();
                    _pollTimer.Interval = 300;
                    _statusLabel.ForeColor = RedText;
                    _statusLabel.Text = "拦截挂载失败";
                }
            }
            catch (Exception ex)
            {
                PluginLogger.Error($"挂载 Hook 流程异常: PID={pid}", ex);
                _pollTimer.Interval = 300;
                _statusLabel.ForeColor = RedText;
                _statusLabel.Text = "拦截挂载失败";
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void TryWatchProcessExit(int pid)
        {
            Process? watchedProc = null;
            try
            {
                watchedProc = Process.GetProcessById(pid);
                watchedProc.EnableRaisingEvents = true;
                watchedProc.Exited += OnWatchedProcessExited;
                if (watchedProc.HasExited)
                {
                    watchedProc.Exited -= OnWatchedProcessExited;
                    watchedProc.Dispose();
                    OnWatchedProcessExited(null, EventArgs.Empty);
                    return;
                }

                _watchedProcess = watchedProc;
                _pollTimer.Stop();
                PluginLogger.Info($"已切换为进程退出事件监听并停止定时器: PID={pid}");
            }
            catch (Exception ex)
            {
                // 无法订阅退出事件时退回低频进程存活检查（不读写游戏内存）
                PluginLogger.Warn($"订阅进程退出事件失败，退回 3000ms 进程存活检查 PID={pid}: {ex.Message}");
                watchedProc?.Dispose();
                _pollTimer.Interval = 3000;
            }
        }

        private async Task InspectAsync()
        {
            if (_isBusy)
            {
                return;
            }

            using var proc = FindGameProcess();
            if (proc == null)
            {
                _statusLabel.ForeColor = TextSecondary;
                _statusLabel.Text = "等待游戏启动...";
                PopulateInitialRows();
                return;
            }

            SetBusy(true);
            int pid = proc.Id;
            _statusLabel.ForeColor = TextPrimary;
            _statusLabel.Text = "检查中...";

            try
            {
                var sw = Stopwatch.StartNew();
                ExdfPatchResult result = await Task.Run(() =>
                    ExdfMemoryPatcher.InspectOnly(pid, WorldPatchRules.DefaultRules));
                PluginLogger.Info(
                    $"手动刷新检查完成: PID={pid}, 匹配页={result.MatchedPages}, " +
                    $"已生效={result.AlreadyMatchedRows}, 跳过={result.MismatchedRows}, 耗时={sw.ElapsedMilliseconds}ms");
                ApplyResultToUi(result);
            }
            catch (Exception ex)
            {
                PluginLogger.Error($"手动刷新检查失败: PID={pid}", ex);
                _statusLabel.ForeColor = RedText;
                _statusLabel.Text = "检查失败";
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void ApplyResultToUi(ExdfPatchResult result, bool fromHook = false)
        {
            _statusLabel.ForeColor = result.FailedRows > 0 || result.MismatchedRows > 0
                ? RedText
                : (result.MatchedPages > 0 ? GreenText : TextSecondary);

            string summary;
            if (result.MatchedPages == 0)
            {
                summary = "游戏尚未加载服务器数据";
            }
            else if (result.FailedRows == 0 && result.MismatchedRows == 0)
            {
                int total = WorldPatchRules.DefaultRules.Count;
                int effective = result.UpdatedRows + result.AlreadyMatchedRows;
                if (effective == total)
                {
                    summary = fromHook
                        ? $"已拦截并恢复 {total} 个服务器大区分组"
                        : $"已生效（{total} 个服务器大区分组正常）";
                }
                else
                {
                    summary = "未生效（需在游戏启动前开启插件）";
                    _statusLabel.ForeColor = OrangeText;
                }
            }
            else
            {
                summary = fromHook ? result.Summary.Replace("已应用", "已拦截") : result.Summary;
            }
            _statusLabel.Text = summary;

            if (result.MatchedPages == 0)
            {
                PopulateInitialRows();
            }
            else
            {
                UpdateListView(result.RowStatuses);
            }
        }

        private void SetBusy(bool busy)
        {
            _isBusy = busy;
            _refreshButton.Enabled = !busy;
        }

        private void PopulateInitialRows()
        {
            _listView.BeginUpdate();
            _listView.Items.Clear();
            foreach (var rule in WorldPatchRules.DefaultRules.OrderBy(r => r.TargetDataCenter).ThenBy(r => r.RowId))
            {
                var item = new ListViewItem(rule.DisplayName)
                {
                    UseItemStyleForSubItems = false,
                    ForeColor = TextPrimary,
                    Group = GetGroupForDataCenter(rule.TargetDataCenter)
                };
                item.SubItems.Add("-").ForeColor = TextSecondary;
                item.SubItems.Add("待检测").ForeColor = TextSecondary;
                _listView.Items.Add(item);
            }
            _listView.EndUpdate();
        }

        private void UpdateListView(IReadOnlyList<WorldRowStatus> statuses)
        {
            if (statuses.Count == 0)
            {
                return;
            }

            _listView.BeginUpdate();
            _listView.Items.Clear();
            foreach (var status in statuses.OrderBy(s => s.Rule.TargetDataCenter).ThenBy(s => s.Rule.RowId))
            {
                var rule = status.Rule;
                var item = new ListViewItem(rule.DisplayName)
                {
                    UseItemStyleForSubItems = false,
                    Group = GetGroupForDataCenter(rule.TargetDataCenter)
                };

                Color stateColor;
                Color rowBg;
                string noteText = FormatFriendlyNote(status);

                if (status.IsPatched)
                {
                    stateColor = GreenText;
                    rowBg = GreenBg;
                }
                else if (status.CurrentDataCenter == rule.ExpectedDataCenter &&
                         status.CurrentLogicalDataCenter == rule.ExpectedLogicalDataCenter &&
                         !status.Note.Contains("跳过") &&
                         !status.Note.Contains("变更") &&
                         !status.Note.Contains("失败"))
                {
                    stateColor = OrangeText;
                    rowBg = OrangeBg;
                }
                else
                {
                    stateColor = RedText;
                    rowBg = RedBg;
                }

                item.BackColor = rowBg;
                item.ForeColor = TextPrimary;

                var currentSub = item.SubItems.Add(FormatDataCenter(status.CurrentDataCenter, status.CurrentLogicalDataCenter));
                currentSub.Tag = status;
                var noteSub = item.SubItems.Add(noteText);

                foreach (ListViewItem.ListViewSubItem sub in item.SubItems)
                {
                    sub.BackColor = rowBg;
                    sub.ForeColor = TextPrimary;
                }

                currentSub.ForeColor = stateColor;
                currentSub.Font = _boldFont;
                noteSub.ForeColor = stateColor;

                _listView.Items.Add(item);
            }
            _listView.EndUpdate();
        }

        private void OnDrawListViewSubItem(object? sender, DrawListViewSubItemEventArgs e)
        {
            if (e.ColumnIndex != 1 || e.SubItem?.Tag is not WorldRowStatus status || !status.IsPatched)
            {
                e.DrawDefault = true;
                return;
            }

            bool isSelected = e.Item != null && e.Item.Selected;
            Color bgColor = isSelected ? SystemColors.Highlight : e.SubItem.BackColor;
            using (var bgBrush = new SolidBrush(bgColor))
            {
                e.Graphics.FillRectangle(bgBrush, e.Bounds);
            }

            string oldText = FormatDataCenterName(status.Rule.ExpectedDataCenter);
            string arrowText = " → ";
            string newText = FormatDataCenter(status.CurrentDataCenter, status.CurrentLogicalDataCenter);

            Color oldColor = isSelected ? SystemColors.HighlightText : TextSecondary;
            Color newColor = isSelected ? SystemColors.HighlightText : e.SubItem.ForeColor;

            const TextFormatFlags flags =
                TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine |
                TextFormatFlags.NoPadding;

            int x = e.Bounds.Left + 6;
            Size oldSize = TextRenderer.MeasureText(e.Graphics, oldText, _strikeoutFont, Size.Empty, flags);
            TextRenderer.DrawText(
                e.Graphics,
                oldText,
                _strikeoutFont,
                new Rectangle(x, e.Bounds.Top, oldSize.Width, e.Bounds.Height),
                oldColor,
                flags);

            x += oldSize.Width;
            Size arrowSize = TextRenderer.MeasureText(e.Graphics, arrowText, Font, Size.Empty, flags);
            TextRenderer.DrawText(
                e.Graphics,
                arrowText,
                Font,
                new Rectangle(x, e.Bounds.Top, arrowSize.Width, e.Bounds.Height),
                oldColor,
                flags);

            x += arrowSize.Width;
            int remainingWidth = Math.Max(0, e.Bounds.Right - x - 4);
            TextRenderer.DrawText(
                e.Graphics,
                newText,
                _boldFont,
                new Rectangle(x, e.Bounds.Top, remainingWidth, e.Bounds.Height),
                newColor,
                flags | TextFormatFlags.EndEllipsis);
        }

        private static string FormatDataCenterName(byte dc)
        {
            return dc switch
            {
                101 => "陆行鸟",
                102 => "莫古力",
                103 => "猫小胖",
                104 => "豆豆柴",
                _ => $"未知 ({dc})"
            };
        }

        private ListViewGroup? GetGroupForDataCenter(byte targetDc)
        {
            return _dcGroups.TryGetValue(targetDc, out var group) ? group : null;
        }

        private static string FormatDataCenter(byte dc, byte ldc)
        {
            if (dc != ldc)
            {
                return $"{dc} / {ldc} (不一致)";
            }

            return dc switch
            {
                101 => "陆行鸟（原版）",
                102 => "莫古力",
                103 => "猫小胖",
                104 => "豆豆柴",
                _ => $"未知 ({dc})"
            };
        }

        private static string FormatFriendlyNote(WorldRowStatus status)
        {
            if (status.IsPatched)
            {
                return "已生效";
            }

            if (status.Note == "未应用")
            {
                return "未生效";
            }

            return status.Note;
        }

        private static Process? FindGameProcess()
        {
            return Process.GetProcessesByName("ffxiv_dx11").FirstOrDefault();
        }
    }
}
