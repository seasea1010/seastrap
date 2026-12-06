// This Source Code Form is subject to the terms of the MIT License.
// If a copy of the MIT was not distributed with this file, You can obtain one at https://opensource.org/licenses/MIT.
// Copyright (C) Leszek Pomianowski and WPF UI Contributors.
// All Rights Reserved.

using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;
using Wpf.Ui.Appearance;
using Wpf.Ui.Interop;

namespace Wpf.Ui.Controls;

/// <summary>
/// Extended <see cref="System.Windows.Window"/> with WPF UI features.
/// </summary>
[ToolboxItem(true)]
[ToolboxBitmap(typeof(UiWindow), "UiWindow.bmp")]
public class UiWindow : System.Windows.Window
{
    #region Private properties

    private WindowInteropHelper _interopHelper = null;

    private HwndSource _hwndSource = null;

    #endregion Private properties

    #region Protected properties

    /// <summary>
    /// Contains helper for accessing this window handle.
    /// </summary>
    protected WindowInteropHelper InteropHelper
    {
        get => _interopHelper ??= new WindowInteropHelper(this);
    }

    /// <summary>
    /// Container WPF presenter handle.
    /// </summary>
    protected HwndSource HwndSource
    {
        get => _hwndSource ??= HwndSource.FromHwnd(InteropHelper.Handle);
    }

    #endregion Protected properties

    #region Public properties

    /// <summary>
    /// Property for <see cref="ExtendsContentIntoTitleBar"/>.
    /// </summary>
    public static readonly DependencyProperty ExtendsContentIntoTitleBarProperty = DependencyProperty.Register(
        nameof(ExtendsContentIntoTitleBar),
        typeof(bool), typeof(UiWindow), new PropertyMetadata(false, OnExtendsContentIntoTitleBarChanged));

    /// <summary>
    /// Property for <see cref="WindowCornerPreference"/>.
    /// </summary>
    public static readonly DependencyProperty WindowCornerPreferenceProperty = DependencyProperty.Register(
        nameof(WindowCornerPreference),
        typeof(WindowCornerPreference), typeof(UiWindow),
        new PropertyMetadata(WindowCornerPreference.Round, OnCornerPreferenceChanged));

    /// <summary>
    /// Property for <see cref="WindowBackdropType"/>.
    /// </summary>
    public static readonly DependencyProperty WindowBackdropTypeProperty = DependencyProperty.Register(
        nameof(WindowBackdropType),
        typeof(BackgroundType), typeof(UiWindow), new PropertyMetadata(BackgroundType.None, OnBackdropTypeChanged));

    /// <summary>
    /// Property for <see cref="DefaultBorderEnabled"/>.
    /// </summary>
    public static readonly DependencyProperty DefaultBorderEnabledProperty = DependencyProperty.Register(
        nameof(DefaultBorderEnabled),
        typeof(bool), typeof(UiWindow), new PropertyMetadata(true));

    /// <summary>
    /// Property for <see cref="DefaultBorderThemeOverwrite"/>.
    /// </summary>
    public static readonly DependencyProperty DefaultBorderThemeOverwriteProperty = DependencyProperty.Register(
        nameof(DefaultBorderThemeOverwrite),
        typeof(ThemeType), typeof(UiWindow), new PropertyMetadata(ThemeType.Unknown));

    /// <summary>
    /// Gets or sets a value determining whether the <see cref="Window"/> content should be extended into title bar.
    /// </summary>
    public bool ExtendsContentIntoTitleBar
    {
        get => (bool)GetValue(ExtendsContentIntoTitleBarProperty);
        set => SetValue(ExtendsContentIntoTitleBarProperty, value);
    }

    /// <summary>
    /// Gets or sets a value determining corner preference for current <see cref="Window"/>.
    /// </summary>
    public WindowCornerPreference WindowCornerPreference
    {
        get => (WindowCornerPreference)GetValue(WindowCornerPreferenceProperty);
        set => SetValue(WindowCornerPreferenceProperty, value);
    }

    /// <summary>
    /// Gets or sets a value determining preferred backdrop type for current <see cref="Window"/>.
    /// </summary>
    public BackgroundType WindowBackdropType
    {
        get => (BackgroundType)GetValue(WindowBackdropTypeProperty);
        set => SetValue(WindowBackdropTypeProperty, value);
    }

    /// <summary>
    /// Should apply the default border to windows.
    /// </summary>
    public bool DefaultBorderEnabled
    {
        get => (bool)GetValue(DefaultBorderEnabledProperty);
        set => SetValue(DefaultBorderEnabledProperty, value);
    }

    /// <summary>
    /// Overwrites the default border theme value.
    /// </summary>
    public ThemeType DefaultBorderThemeOverwrite
    {
        get => (ThemeType)GetValue(DefaultBorderThemeOverwriteProperty);
        set => SetValue(DefaultBorderThemeOverwriteProperty, value);
    }

    #endregion Public properties

    #region Constructors

    /// <summary>
    /// Creates new instance and sets default style.
    /// </summary>
    public UiWindow()
    {
        SetResourceReference(StyleProperty, typeof(UiWindow));
    }

    /// <summary>
    /// Overrides default properties.
    /// </summary>
    static UiWindow()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(UiWindow), new FrameworkPropertyMetadata(typeof(UiWindow)));
        HeightProperty.OverrideMetadata(typeof(UiWindow), new FrameworkPropertyMetadata(600d));
        WidthProperty.OverrideMetadata(typeof(UiWindow), new FrameworkPropertyMetadata(1100d));
        MinHeightProperty.OverrideMetadata(typeof(UiWindow), new FrameworkPropertyMetadata(320d));
        MinWidthProperty.OverrideMetadata(typeof(UiWindow), new FrameworkPropertyMetadata(460d));
        //WindowStyleProperty.OverrideMetadata(typeof(UiWindow), new FrameworkPropertyMetadata(WindowStyle.SingleBorderWindow));
        //AllowsTransparencyProperty.OverrideMetadata(typeof(UiWindow), new FrameworkPropertyMetadata(false));
    }

    #endregion Constructors

    #region Protected methods

    /// <inheritdoc />
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        ApplyWindowCornerPreferenceInternal(WindowCornerPreference);
        ExtendsContentIntoTitleBarInternal(ExtendsContentIntoTitleBar);
        ApplyWindowBackdropInternal(WindowBackdropType);
    }

    /// <summary>
    /// This virtual method is called when <see cref="ExtendsContentIntoTitleBar"/> is changed.
    /// </summary>
    protected virtual void OnExtendsContentIntoTitleBarChanged(bool oldValue, bool newValue)
    {
        if (oldValue == newValue)
            return;

        ExtendsContentIntoTitleBarInternal(newValue);

        if (newValue)
        {
            // A backdrop may have been requested before content was extended
            // into the title bar (XAML/code property-set order is not
            // guaranteed). Apply it now that the invariant holds.
            if (WindowBackdropType != BackgroundType.Disable &&
                WindowBackdropType != BackgroundType.None &&
                WindowBackdropType != BackgroundType.Unknown)
                ApplyWindowBackdropInternal(WindowBackdropType);
        }
        else if (InteropHelper.Handle != IntPtr.Zero)
        {
            // Strip any native backdrop, but do not touch Background:
            // restoring an opaque background here would break genuinely
            // transparent (layered) windows.
            UnsafeNativeMethods.RemoveWindowBackdrop(InteropHelper.Handle);

            if (AppearanceData.HasHandle(InteropHelper.Handle))
                AppearanceData.RemoveHandle(InteropHelper.Handle);
        }
    }

    /// <summary>
    /// Private <see cref="ExtendsContentIntoTitleBarProperty"/> property callback.
    /// </summary>
    private static void OnExtendsContentIntoTitleBarChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UiWindow window)
            return;

        window.OnExtendsContentIntoTitleBarChanged((bool)e.OldValue, (bool)e.NewValue);
    }

    /// <summary>
    /// This virtual method is called when <see cref="WindowCornerPreference"/> is changed.
    /// </summary>
    protected virtual void OnCornerPreferenceChanged(WindowCornerPreference oldValue, WindowCornerPreference newValue)
    {
        if (oldValue == newValue)
            return;

        ApplyWindowCornerPreferenceInternal(newValue);
    }

    /// <summary>
    /// Private <see cref="WindowCornerPreference"/> property callback.
    /// </summary>
    private static void OnCornerPreferenceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UiWindow window)
            return;

        window.OnCornerPreferenceChanged((WindowCornerPreference)e.OldValue, (WindowCornerPreference)e.NewValue);
    }

    /// <summary>
    /// This virtual method is called when <see cref="WindowBackdropType"/> is changed.
    /// </summary>
    protected virtual void OnBackdropTypeChanged(BackgroundType oldValue, BackgroundType newValue)
    {
        if (oldValue == newValue)
            return;

        ApplyWindowBackdropInternal(newValue);
    }

    /// <summary>
    /// Private <see cref="WindowBackdropType"/> property callback.
    /// </summary>
    private static void OnBackdropTypeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UiWindow window)
            return;

        window.OnBackdropTypeChanged((BackgroundType)e.OldValue, (BackgroundType)e.NewValue);
    }

    #endregion Protected methods

    #region Private methods

    private void ApplyWindowCornerPreferenceInternal(WindowCornerPreference cornerPreference)
    {
        if (InteropHelper.Handle == IntPtr.Zero)
            return;

        UnsafeNativeMethods.ApplyWindowCornerPreference(InteropHelper.Handle, cornerPreference);
    }

    private void ApplyWindowBackdropInternal(BackgroundType backdropType)
    {
        if (backdropType == BackgroundType.Disable)
        {
            // Actually disable: strip any native backdrop applied earlier
            // and forget the handle so theme changes do not re-apply it.
            // Background is left untouched so transparent windows stay
            // transparent.
            if (InteropHelper.Handle != IntPtr.Zero)
            {
                UnsafeNativeMethods.RemoveWindowBackdrop(InteropHelper.Handle);

                if (AppearanceData.HasHandle(InteropHelper.Handle))
                    AppearanceData.RemoveHandle(InteropHelper.Handle);
            }

            return;
        }

        if (backdropType == BackgroundType.Unknown || backdropType == BackgroundType.None)
        {
            // Removes backdrop and tries to restore default background
            Appearance.Background.Remove(this);

            return;
        }

        // A backdrop is cosmetic: never crash the app because properties
        // were set in an unexpected order or a window opted out of
        // extending content into the title bar (e.g. a genuinely
        // transparent layered window). Skip applying; if
        // ExtendsContentIntoTitleBar later becomes true,
        // OnExtendsContentIntoTitleBarChanged re-applies the backdrop.
        if (!ExtendsContentIntoTitleBar)
            return;

        if (backdropType == BackgroundType.Aero && !AllowsTransparency)
            return;

        if (backdropType == BackgroundType.Acrylic && !Win32.Utilities.IsOSWindows11Insider1OrNewer &&
            !AllowsTransparency)
            return;

        // Set backdrop effect and remove background from window and it's composition area
        Appearance.Background.Apply(this, WindowBackdropType);
    }

    private void ExtendsContentIntoTitleBarInternal(bool extendContent)
    {
        if (!extendContent)
        {
            WindowChrome.SetWindowChrome(this, null);

            return;
        }

        UnsafeNativeMethods.RemoveWindowTitlebar(this);

        // TODO: Rewrite custom window chrome

        bool win11beta = Environment.OSVersion.Version.Build > 21000 && Environment.OSVersion.Version.Build < 22000;

        WindowChrome.SetWindowChrome(this,
            new WindowChrome
            {
                CaptionHeight = 1,
                CornerRadius = new CornerRadius(4),
                GlassFrameThickness = new Thickness(win11beta ? 0 : -1),
                ResizeBorderThickness = this.ResizeMode == ResizeMode.NoResize ? new Thickness(0) : new Thickness(4),
                UseAeroCaptionButtons = false
            });
    }

    #endregion Private methods
}
