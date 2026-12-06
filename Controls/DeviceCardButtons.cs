// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MIWIHomeDeck.Controls;

// Dedicated style keys keep every card from subscribing to the unrelated application-wide
// Button.<class> rules and the Fluent button theme. Input, command and automation behavior
// still comes from Button / ToggleButton; the existing card styles supply the appearance.
public sealed class DeviceCardButton : Button
{
    /// <summary>长按（约 0.5 秒）后执行的命令：用来进入批量图标多选。</summary>
    public static readonly StyledProperty<ICommand?> LongPressCommandProperty =
        AvaloniaProperty.Register<DeviceCardButton, ICommand?>(nameof(LongPressCommand));

    public static readonly StyledProperty<object?> LongPressCommandParameterProperty =
        AvaloniaProperty.Register<DeviceCardButton, object?>(nameof(LongPressCommandParameter));

    /// <summary>多选模式下点击卡片执行的命令：切换这一台的勾选，而不是打开详情。</summary>
    public static readonly StyledProperty<ICommand?> ToggleCommandProperty =
        AvaloniaProperty.Register<DeviceCardButton, ICommand?>(nameof(ToggleCommand));

    /// <summary>宿主当前是否处于批量图标多选模式。</summary>
    public static readonly StyledProperty<bool> IsSelectModeProperty =
        AvaloniaProperty.Register<DeviceCardButton, bool>(nameof(IsSelectMode));

    public ICommand? LongPressCommand
    {
        get => GetValue(LongPressCommandProperty);
        set => SetValue(LongPressCommandProperty, value);
    }

    public object? LongPressCommandParameter
    {
        get => GetValue(LongPressCommandParameterProperty);
        set => SetValue(LongPressCommandParameterProperty, value);
    }

    public ICommand? ToggleCommand
    {
        get => GetValue(ToggleCommandProperty);
        set => SetValue(ToggleCommandProperty, value);
    }

    public bool IsSelectMode
    {
        get => GetValue(IsSelectModeProperty);
        set => SetValue(IsSelectModeProperty, value);
    }

    /// <summary>批量图标多选时这一台是否勾中：模板据此在卡片外侧画发光描边。</summary>
    public static readonly StyledProperty<bool> IsBatchSelectedProperty =
        AvaloniaProperty.Register<DeviceCardButton, bool>(nameof(IsBatchSelected));

    public bool IsBatchSelected
    {
        get => GetValue(IsBatchSelectedProperty);
        set => SetValue(IsBatchSelectedProperty, value);
    }

    private const int HoldMilliseconds = 520;
    private const double MoveTolerance = 10;

    private DispatcherTimer? _holdTimer;
    private Point _pressOrigin;
    private bool _suppressClick;

    private bool _textRemeasurePending;

    protected override Type StyleKeyOverride => typeof(DeviceCardButton);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (LongPressCommand is null) return;

        // 鼠标按左键或手指按住都算长按起点
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Pointer.Type != PointerType.Touch)
            return;

        _pressOrigin = e.GetPosition(this);
        _suppressClick = false;
        _holdTimer ??= CreateHoldTimer();
        _holdTimer.Stop();
        _holdTimer.Start();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_holdTimer?.IsEnabled != true) return;

        // 手指 / 鼠标移动超过阈值就当成滚动或拖拽，取消长按
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _pressOrigin.X) > MoveTolerance ||
            Math.Abs(p.Y - _pressOrigin.Y) > MoveTolerance)
            _holdTimer.Stop();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        _holdTimer?.Stop();
        base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _holdTimer?.Stop();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnClick()
    {
        // 长按已经进了多选，松开这一下不再触发「打开详情」
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }

        // 多选模式：点卡片 = 勾选 / 取消勾选
        if (IsSelectMode && ToggleCommand is { } toggle && DataContext is { } data)
        {
            if (toggle.CanExecute(data)) toggle.Execute(data);
            return;
        }

        base.OnClick();
    }

    private DispatcherTimer CreateHoldTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoldMilliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (LongPressCommand is not { } command) return;

            var parameter = LongPressCommandParameter ?? DataContext;
            if (!command.CanExecute(parameter)) return;

            _suppressClick = true;
            command.Execute(parameter);
        };
        return timer;
    }

    /// <summary>
    /// 卡片容器会被回收复用：换上新设备后，卡片里带 TextTrimming 的文字（名称、房间）
    /// 可能还留着上一次（空数据）量出来的宽度，上屏就是一片空白，滚出再滚回来才自愈。
    /// 数据一换就把卡片里的文字全部标脏，保证首帧量出来的就是当前设备的文字。
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty && !ReferenceEquals(change.OldValue, change.NewValue))
            _textRemeasurePending = true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_textRemeasurePending && DataContext is not null)
        {
            _textRemeasurePending = false;
            InvalidateTextMeasure(invalidOnly: false);
        }

        var size = base.MeasureOverride(availableSize);

        // 兜底：文字非空却量出 0 宽，说明这一格的测量被缓存挡掉了，补量一次。
        if (InvalidateTextMeasure(invalidOnly: true))
            size = base.MeasureOverride(availableSize);

        return size;
    }

    private bool InvalidateTextMeasure(bool invalidOnly)
    {
        var touched = false;
        foreach (var text in this.GetVisualDescendants().OfType<TextBlock>())
        {
            if (string.IsNullOrEmpty(text.Text)) continue;
            if (invalidOnly && text.DesiredSize.Width > 0.5) continue;
            text.InvalidateMeasure();
            touched = true;
        }

        return touched;
    }
}

public sealed class DevicePowerButton : ToggleButton
{
    /// <summary>批量图标多选时停用：点卡片是勾选，别顺手把灯开关了。</summary>
    public static readonly StyledProperty<bool> IsSelectModeProperty =
        AvaloniaProperty.Register<DevicePowerButton, bool>(nameof(IsSelectMode));

    public bool IsSelectMode
    {
        get => GetValue(IsSelectModeProperty);
        set => SetValue(IsSelectModeProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(DevicePowerButton);

    protected override void OnClick()
    {
        if (IsSelectMode) return;
        base.OnClick();
    }
}

public sealed class DeviceMoreButton : Button
{
    protected override Type StyleKeyOverride => typeof(DeviceMoreButton);
}
