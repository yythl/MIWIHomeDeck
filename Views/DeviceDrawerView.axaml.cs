// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace MIWIHomeDeck.Views;

public partial class DeviceDrawerView : UserControl
{
    /// <summary>
    /// 设备页签改用滚轮横向滚动：页签多、名字长时不再需要拖底部那条进度条。
    /// 滚轮向上 / 向下都按固定步长左移 / 右移，到两端自动停住。
    /// </summary>
    private void OnTabStripWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.Delta.Y == 0) return;

        var max = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
        var next = Math.Clamp(scroll.Offset.X - e.Delta.Y * 56, 0, max);
        scroll.Offset = new Vector(next, scroll.Offset.Y);
        e.Handled = true;
    }

    /// <summary>
    /// 分栏全屏时列数超过窗口宽度：滚轮上下滚 = 左右滚，逐栏查看，不出现横向进度条。
    /// </summary>
    private void OnSplitWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.Delta.Y == 0) return;

        var max = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
        if (max <= 0) return;
        var next = Math.Clamp(scroll.Offset.X - e.Delta.Y * 120, 0, max);
        scroll.Offset = new Vector(next, scroll.Offset.Y);
        e.Handled = true;
    }
}
