using System.ComponentModel;
using EliteSIP.App.Resources;
using EliteSIP.App.Theme;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace EliteSIP.App.Panel;

/// <summary>
/// Панель софтфона — перевод <c>Panel/PanelWindow.xaml.cs</c> Windows-версии.
/// </summary>
///
/// <remarks>
/// <para>
/// Поведение то же, и почему оно такое, сказано там. Коротко:
/// </para>
/// <list type="bullet">
/// <item>место и размер, выбранные оператором, переживают перезапуск — но
/// только если окно в них ещё помещается на экран;</item>
/// <item>окно, растущее по содержимому (перевод, вторая линия), растёт вверх:
/// нижняя кромка остаётся там, где её поставили над CRM;</item>
/// <item>высота не больше рабочей области экрана: не влезающие макросы
/// ужимаются (<see cref="FitMacroHeight"/>) до 30 точек;</item>
/// <item>закрытие при живом значке прячет панель, а не выходит.</item>
/// </list>
/// <para>
/// Чего нет: увеличения содержимого вслед за шириной. В Windows-версии предел
/// увеличения стоит 1,0 — то есть оно выключено, — и переносить выключенное
/// незачем.
/// </para>
/// </remarks>
public partial class PanelWindow : Window
{
    /// <summary>Нижний предел клавиши макроса при ужатии под экран — тот же, что у Windows.</summary>
    internal const double MinimumMacroHeight = 30;

    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _microphoneMeterClock;

    internal Func<double>? ReadMicrophoneLevel { get; init; }

    /// <summary>Нижняя кромка в пикселях экрана — то, что держится при росте окна.</summary>
    private int _bottomEdge;

    private bool _opened;

    /// <summary>
    /// Левая кромка, поставленная нами при первом показе (справа внизу), пока
    /// оператор сам не передвинул окно. Такое место не запоминается.
    /// </summary>
    private int? _autoLeft;

    public PanelWindow()
        : this(new PanelViewModel())
    {
    }

    public PanelWindow(PanelViewModel model)
    {
        InitializeComponent();
        Model = model;
        DataContext = model;
        UpdateCaption();

        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => Model.Tick());

        Model.PropertyChanged += OnModelChanged;
        // Ушли в другую программу или потащили панель — вопрос прячется: он
        // поверх всего, закрывал бы CRM и за окном сам не едет.
        Deactivated += (_, _) => { CloseConfirm(); RefreshUpdateOffer(); };
        Activated += (_, _) => RefreshUpdateOffer();
        PositionChanged += (_, _) => CloseConfirm();
        Model.Macros.CollectionChanged += (_, _) => Dispatcher.UIThread.Post(Relayout, DispatcherPriority.Loaded);

        StatusRow.SizeChanged += (_, change) => ProfilePill.MaxWidth = Math.Max(120, change.NewSize.Width * 0.6);
        UpdateRows();

        VolumeSlider.Attach(PeerVolume);
        _microphoneMeterClock = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
        {
            CallMicrophoneMeter.Level = IsVisible && WindowState != WindowState.Minimized
                ? ReadMicrophoneLevel?.Invoke() ?? 0
                : 0;
        });
        VolumeSlider.Attach(MicrophoneVolume);
    }

    internal Action? InstallUpdate { get; set; }
    internal Action? DismissUpdate { get; set; }

    /// <summary>Версия в капле над профилем; <see langword="null"/> — предлагать нечего.</summary>
    internal Version? UpdateOfferVersion { get; private set; }

    internal void SetUpdateOffer(Version? version, string? notes)
    {
        UpdateOfferVersion = version;
        if (version is not null)
        {
            ProfileUpdateVersion.Text = version.ToString(3);
            AutomationProperties.SetName(ProfileUpdateVersion, Strings.Format("UpdateBubbleVersion", ProfileUpdateVersion.Text));
            ToolTip.SetTip(ProfileUpdateVersion, string.IsNullOrWhiteSpace(notes) ? null : notes);
        }
        RefreshUpdateOffer();
    }

    private void RefreshUpdateOffer()
    {
        // Свойства окна меняются и до InitializeComponent.
        if (ProfileUpdatePopup is not null)
        {
            ProfileUpdatePopup.IsOpen = UpdateOfferVersion is not null && IsVisible && IsActive && WindowState != WindowState.Minimized;
        }
    }

    /// <summary>Кончик капли — над серединой капсулы, даже если капля упёрлась в край экрана.</summary>
    private void OnProfileUpdateOpened(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (TopLevel.GetTopLevel(ProfileUpdateBubble) is not { } bubbleTop || TopLevel.GetTopLevel(ProfilePill) is not { } pillTop)
        {
            return;
        }

        var pillCenter = ProfilePill.PointToScreen(new Point(ProfilePill.Bounds.Width / 2, 0)).X / pillTop.RenderScaling;
        var origin = ProfileUpdateBubble.PointToScreen(new Point(0, 0)).X / bubbleTop.RenderScaling;
        var left = Math.Clamp(pillCenter - origin - 8 - ProfileUpdateArrow.Width / 2, 4, Math.Max(4, ProfileUpdateBubble.Bounds.Width - 36));
        ProfileUpdateArrow.Margin = new Thickness(left, -1, 0, 0);
    }, DispatcherPriority.Loaded);

    private void OnInstallUpdate(object? sender, RoutedEventArgs args) => InstallUpdate?.Invoke();

    private void OnDismissUpdate(object? sender, RoutedEventArgs args) => DismissUpdate?.Invoke();

    public PanelViewModel Model { get; }

    public Func<(double Left, double Top)?>? RestorePlacement { get; init; }

    public Action<double, double>? SavePlacement { get; init; }

    public Func<(double Width, double Height)?>? RestoreSize { get; init; }

    public Action<double, double>? SaveSize { get; init; }

    /// <summary>
    /// Можно ли закрыть окно по-настоящему — только на выходе из приложения.
    /// Иначе закрытие прячет или сворачивает панель (<see cref="HidesToTray"/>).
    /// </summary>
    public bool AllowsClosing { get; set; }

    /// <summary>
    /// Прятать ли панель в значок при закрытии. Нет значка (GNOME без
    /// AppIndicator) — панель сворачивается: невидимый софтфон без выхода
    /// хуже свёрнутого. Пока наличие значка не выяснено — сворачивать.
    /// </summary>
    public bool HidesToTray { get; set; }

    /// <summary>
    /// Высота к ширине у панели при первом показе — вытянутая, а не по
    /// содержимому: 4 : 3 (324 × 432). Было 2 : 1, как экран телефона, —
    /// 22 октября 2026 заказчик попросил ниже в полтора раза.
    /// </summary>
    internal const double PhoneAspect = 4.0 / 3.0;

    /// <summary>
    /// Высота при первом показе: <see cref="PhoneAspect"/> от ширины, но не
    /// ниже содержимого и не выше рабочей области экрана.
    /// </summary>
    internal static double InitialHeight(double width, double content, double room) =>
        Math.Min(Math.Max(Math.Round(width * PhoneAspect), content), room);

    /// <summary>Сколько ужать клавиши макросов, чтобы панель влезла; <c>null</c> — не нужно.</summary>
    ///
    /// <remarks>Та же формула, что у Windows: лишнее делится на ряды поровну.</remarks>
    internal static double? FitMacroHeight(double content, double room, int rows, double macroHeight)
    {
        if (content <= room || rows <= 0)
        {
            return null;
        }

        return Math.Max(MinimumMacroHeight, macroHeight - Math.Ceiling((content - room) / rows));
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (!_opened)
        {
            _opened = true;

            if (RestoreSize?.Invoke() is { } size && size.Width >= MinWidth)
            {
                SizeToContent = SizeToContent.Manual;
                Width = size.Width;
                Height = Math.Max(size.Height, MinHeight);
            }
            else
            {
                // Первый показ — вытянутое окно, как экран телефона, а не
                // почти квадрат по содержимому: лишнюю высоту забирают клавиши
                // (растяжение строк). Пределы — содержимое и экран.
                Relayout();
                SizeToContent = SizeToContent.Manual;
                Height = InitialHeight(Width, MinHeight, MaxHeight);
            }

            Restore();
            UpdateClock();
        }

        Relayout();
        KeepOnScreen();
        _bottomEdge = Position.Y + PixelHeight();
    }

    protected override void OnResized(WindowResizedEventArgs e)
    {
        base.OnResized(e);

        if (!_opened || WindowState is not WindowState.Normal)
        {
            return;
        }

        if (e.Reason is WindowResizeReason.User)
        {
            // Оператор тянет край — окно больше не по содержимому, и размер
            // его, а не наш. На Windows это делал WM_ENTERSIZEMOVE.
            SizeToContent = SizeToContent.Manual;
            SaveSize?.Invoke(Width, Height);
            _bottomEdge = Position.Y + PixelHeight();
            return;
        }

        if (SizeToContent is SizeToContent.Manual)
        {
            _bottomEdge = Position.Y + PixelHeight();
            return;
        }

        // Выросло по содержимому — растём вверх.
        if (_bottomEdge > 0)
        {
            Position = new PixelPoint(Position.X, _bottomEdge - PixelHeight());
            KeepOnScreen();
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (!AllowsClosing)
        {
            e.Cancel = true;
            SaveCurrentPlacement();

            if (HidesToTray)
            {
                Hide();
            }
            else
            {
                WindowState = WindowState.Minimized;
            }

            return;
        }

        SaveCurrentPlacement();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty || change.Property == IsVisibleProperty)
        {
            RefreshUpdateOffer();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _opened = false;
        _clock.Stop();
        _microphoneMeterClock.Stop();
        Model.PropertyChanged -= OnModelChanged;
        base.OnClosed(e);
    }

    /// <summary>Запомнить место — по движению окна, а не на выходе: выход бывает и аварийным.</summary>
    internal void SaveCurrentPlacement()
    {
        if (WindowState is WindowState.Normal && _opened && !IsAutoPlaced())
        {
            _autoLeft = null;
            var scale = DesktopScaling;
            SavePlacement?.Invoke(Position.X / scale, Position.Y / scale);
        }
    }

    private void UpdateCaption() => Title = $"EliteSIP — {LinuxStrings.Get("PanelYourNumber")}: {Model.StatusTitle}";

    private void UpdateClock()
    {
        if (_opened && Model.IsInCall)
        {
            _microphoneMeterClock.Start();
        }
        else
        {
            _microphoneMeterClock.Stop();
            CallMicrophoneMeter.Level = 0;
        }

        if (_opened && Model.Lines.Count > 0)
        {
            if (!_clock.IsEnabled)
            {
                Model.Tick();
                _clock.Start();
            }
        }
        else
        {
            _clock.Stop();
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(PanelViewModel.IsInCall))
        {
            UpdateClock();
            // Разговор кончился — его всплывающие окна закрываются вместе с ним.
            if (!Model.IsInCall)
            {
                _confirmed = null;
                CloseConfirm();
                Model.CancelTransferEntry();
            }
        }
        if (change.PropertyName == nameof(PanelViewModel.StatusTitle)) { UpdateCaption(); }
        if (change.PropertyName is nameof(PanelViewModel.IsTransferEntryVisible) && !Model.IsTransferEntryVisible)
        { Dispatcher.UIThread.Post(() => DialedField.Focus(), DispatcherPriority.Loaded); }
        if (change.PropertyName is nameof(PanelViewModel.IsTransferEntryVisible)
            or nameof(PanelViewModel.HasMacros)
            or nameof(PanelViewModel.ShowsVolume)
            or nameof(PanelViewModel.MacroColumns)
            or nameof(PanelViewModel.MacroHeight)
            or nameof(PanelViewModel.IsInCall)
            or nameof(PanelViewModel.Trouble))
        {
            Dispatcher.UIThread.Post(Relayout, DispatcherPriority.Loaded);
        }
    }

    /// <summary>Строки середины по модели — для проверок раскладки без показа окна.</summary>
    internal void RelayoutForTests() => UpdateRows();

    private void Relayout()
    {
        if (!_opened) { return; }
        UpdateRows();
        UpdateMinimumHeight();

        // Вернули ползунки или макросы — окно вырастает под них, а не прячет
        // клавиши под сеткой.
        if (SizeToContent is SizeToContent.Manual && Height < MinHeight)
        {
            Height = MinHeight;
        }
    }

    /// <summary>
    /// Высоты строк середины — то, что WPF-разметка делала триггерами на
    /// <c>RowDefinition</c>.
    /// </summary>
    ///
    /// <remarks>
    /// Порядок растягивания с ноября 2026: макросы, затем клавиши управления.
    /// Поле номера, громкость и «Позвонить» постоянной высоты.
    /// </remarks>
    private void UpdateRows()
    {
        var macros = Model.HasMacros;
        var keys = Middle.RowDefinitions[2];
        var grid = Middle.RowDefinitions[4];

        // Растягивание по очереди: с макросами всё лишнее — им, клавиши и
        // громкость своей высоты; без макросов — клавишам. Громкость не растёт.
        keys.Height = macros ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        grid.Height = macros ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        grid.MinHeight = macros ? Model.MacroGridMinHeight : 0;

        // Ползунки громкости можно убрать в оформлении: их строки схлопываются,
        // а в ряду клавиш появляется четвёртая — микрофон; при макросах
        // клавиши остаются своей высоты.
        var volume = Model.ShowsVolume;
        var rows = ControlKeys.RowDefinitions;
        for (var index = 0; index < 4; index++)
        {
            var gap = index % 2 == 1;
            rows[index].MinHeight = volume && !gap ? 72 : 0;
            rows[index].Height = !volume ? new GridLength(0) : gap ? new GridLength(8) : new GridLength(1, GridUnitType.Star);
        }

        rows[4].Height = new GridLength(40);
        rows[4].MinHeight = 40;
        KeysRow.ColumnDefinitions = new ColumnDefinitions(volume ? "*,8,*,8,*,0,0" : "*,8,*,8,*,8,*");
        ControlKeys.InvalidateMeasure();
        Middle.InvalidateMeasure();

        Macros.IsVisible = macros;
        MacroGap.IsVisible = Model.HasMacros;
    }

    /// <summary>
    /// Нижний предел высоты — содержимое на нынешней ширине, но не больше экрана.
    /// </summary>
    private void UpdateMinimumHeight()
    {
        var width = Frame.Bounds.Width > 0 ? Frame.Bounds.Width : Width;
        if (width <= 0 || double.IsNaN(width))
        {
            return;
        }

        Model.MacroHeightLimit = double.PositiveInfinity;
        var content = MeasureContent(width);
        var room = WorkAreaHeight();

        if (FitMacroHeight(content, room, MacroRows(), Model.MacroHeight) is { } limit)
        {
            Model.MacroHeightLimit = limit;
            content = MeasureContent(width);
        }

        MinHeight = Math.Ceiling(Math.Min(content, room));
        MaxHeight = Math.Max(MinHeight, room);
    }

    private double MeasureContent(double width)
    {
        Frame.Measure(new Size(width, double.PositiveInfinity));
        return Frame.DesiredSize.Height + (Content == Frame ? 0 : 34);
    }

    private int MacroRows()
    {
        if (!Model.HasMacros)
        {
            return 0;
        }

        var columns = Math.Max(1, Model.MacroColumns);
        return (Model.Macros.Count + columns - 1) / columns;
    }

    /// <summary>Рабочая область экрана окна в точках; без экрана — без предела.</summary>
    ///
    /// <remarks>
    /// Рамку окна рисует оконный менеджер, и её высоты клиент не знает до
    /// показа; FrameSize появляется после первого показа. До него берётся
    /// поправка в 40 точек — обычная полоса заголовка Muffin.
    /// </remarks>
    private double WorkAreaHeight()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen)
        {
            return double.PositiveInfinity;
        }

        var chrome = FrameSize is { } frame ? frame.Height - ClientSize.Height : 40;
        return (screen.WorkingArea.Height / screen.Scaling) - Math.Max(0, chrome);
    }

    private int PixelHeight() => (int)Math.Round((FrameSize?.Height ?? Bounds.Height) * DesktopScaling);

    private void KeepOnScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen)
        {
            return;
        }

        var work = screen.WorkingArea;
        var height = PixelHeight();
        var y = Position.Y;

        if (y + height > work.Bottom)
        {
            y = Math.Max(work.Y, work.Bottom - height);
        }

        if (y < work.Y)
        {
            y = work.Y;
        }

        if (y != Position.Y)
        {
            Position = new PixelPoint(Position.X, y);
        }

        _bottomEdge = Position.Y + height;
    }

    private void Restore()
    {
        if (RestorePlacement?.Invoke() is not { } placement)
        {
            PlaceBottomRight();
            return;
        }

        // Место — только если окно туда целиком помещается: монитор, на
        // котором его оставили, могли отключить.
        var scale = DesktopScaling;
        var wanted = new PixelRect(
            (int)Math.Round(placement.Left * scale),
            (int)Math.Round(placement.Top * scale),
            (int)Math.Round(Width * scale),
            Math.Max(1, PixelHeight()));

        if (!Screens.All.Any(screen => screen.Bounds.Contains(wanted)))
        {
            return;
        }

        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = wanted.Position;
    }

    /// <summary>Место по умолчанию — правый нижний угол рабочей области.</summary>
    private void PlaceBottomRight()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
        {
            return;
        }

        var work = screen.WorkingArea;
        var width = (int)Math.Round((FrameSize?.Width ?? Width) * DesktopScaling);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(work.Right - width, Math.Max(work.Y, work.Bottom - Math.Max(1, PixelHeight())));
        _autoLeft = Position.X;
    }

    /// <summary>Стоит ли окно там, куда его поставили мы: по левой кромке и по низу экрана.</summary>
    private bool IsAutoPlaced()
    {
        if (_autoLeft is not { } left || Position.X != left)
        {
            return false;
        }

        return Screens.ScreenFromWindow(this) is not { } screen
            || Position.Y + PixelHeight() >= screen.WorkingArea.Bottom - 2
            || Position.Y <= screen.WorkingArea.Y;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        SaveCurrentPlacement();
    }

    private void OnDialedNumberKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Enter)
        {
            return;
        }

        if (Model.CallOrHangUp?.CanExecute(null) is true)
        {
            Model.CallOrHangUp.Execute(null);
            e.Handled = true;
        }
    }

    private void OnDialedNumberTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text is { Length: 1 } text)
        {
            Model.KeyPressed?.Invoke(text[0]);
        }
    }

    private void OnClearNumberClick(object? sender, RoutedEventArgs e) => Model.DialedNumber = string.Empty;

    private void OnProfileClick(object? sender, RoutedEventArgs e)
    {
        FillProfiles();
        ProfileMenu.Open(ProfilePill);
    }

    /// <summary>
    /// Профили сотрудника — в начало меню капсулы, по одному на номер; один
    /// профиль — прежняя строка «номер · подпись».
    /// </summary>
    private void FillProfiles()
    {
        foreach (var stale in ProfileMenu.Items.OfType<MenuItem>().Where(item => Equals(item.Tag, "profile")).ToList())
        {
            ProfileMenu.Items.Remove(stale);
        }

        var choices = Model.ReadProfiles?.Invoke() ?? [];
        var many = choices.Count > 1;
        SingleProfile.IsVisible = !many;

        if (!many)
        {
            return;
        }

        for (var i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            MenuItem item = new()
            {
                Header = EliteSIP.App.Theme.Emoji.Block(choice.Title),
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = choice.IsActive,
                Tag = "profile",
            };

            item.Click += (_, _) =>
            {
                if (!choice.IsActive)
                {
                    Model.SwitchProfile?.Invoke(choice.ProfileId);
                }
            };

            ProfileMenu.Items.Insert(i, item);
        }
    }

    private void OnTransferClick(object? sender, RoutedEventArgs e)
    {
        Model.ShowTransferEntry();
        Dispatcher.UIThread.Post(() => TransferField.Focus(), DispatcherPriority.Loaded);
    }

    private void OnCancelTransferClick(object? sender, RoutedEventArgs e) => Model.CancelTransferEntry();

    /// <summary>Что сделать по «Да» во всплывающем подтверждении.</summary>
    private Action? _confirmed;

    /// <summary>Клавиша, о которой спрашивают: подсвечена, пока окно открыто.</summary>
    private ToggleButton? _asking;

    /// <summary>
    /// Спросить подтверждение над клавишами. Клавиша подсвечивается, а в окне
    /// стоит её значок — иначе непонятно, к чему вопрос.
    /// </summary>
    private void Confirm(ToggleButton key, string glyph, string question, string action, Action confirmed)
    {
        ConfirmIcon.Glyph = glyph;
        ConfirmText.Text = question;
        ConfirmAction.Content = action;
        // Вопрос о другой клавише снимает подсветку с прежней.
        CloseConfirm();
        _confirmed = confirmed;
        _asking = key;
        key.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        ConfirmPopup.PlacementTarget = key;
        ConfirmPopup.IsOpen = true;
        Dispatcher.UIThread.Post(() => ConfirmAction.Focus(), DispatcherPriority.Input);
    }

    /// <summary>
    /// Закрыть вопрос и снять подсветку с его клавиши — сразу, а не по
    /// <c>Closed</c>: тот может прийти позже щелчка по соседней клавише и
    /// гасил бы уже её, оставляя прежнюю подсвеченной.
    /// </summary>
    private void CloseConfirm()
    {
        ConfirmPopup.IsOpen = false;
        _asking?.SetCurrentValue(ToggleButton.IsCheckedProperty, ReferenceEquals(_asking, HoldKey) ? Model.IsOnHold : Model.IsConferenceStarted);
        _asking = null;
    }

    /// <summary>Закрыли щелчком мимо — подсветка уходит так же сразу.</summary>
    private void OnConfirmPopupClosed(object? sender, EventArgs e) => CloseConfirm();

    /// <summary>Enter — действие, Esc — отмена, как у вопросов macOS.</summary>
    private void OnConfirmPopupKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseConfirm(); e.Handled = true; }
        else if (e.Key == Key.Enter) { OnConfirmClick(sender, e); e.Handled = true; }
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        var confirmed = _confirmed;
        _confirmed = null;
        CloseConfirm();
        confirmed?.Invoke();
    }

    private void OnConfirmCancelClick(object? sender, RoutedEventArgs e) => CloseConfirm();

    /// <summary>
    /// Стрелка — точно под значком своей клавиши, как у macOS, даже когда
    /// окно сдвинуто от края экрана; встало над клавишей — стрелка снизу.
    /// </summary>
    private void OnBubbleOpened(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (sender is not Popup { Child: Control bubble, PlacementTarget: Control key } popup
            || TopLevel.GetTopLevel(bubble) is null || TopLevel.GetTopLevel(key) is null)
        {
            return;
        }

        var (up, down) = ReferenceEquals(popup, TransferPopup) ? (TransferArrowUp, TransferArrowDown) : (ConfirmArrowUp, ConfirmArrowDown);
        var mark = key.GetVisualDescendants().OfType<Icon>().FirstOrDefault(icon => icon.IsVisible && icon.Bounds.Width > 0) as Control ?? key;
        var keyScaling = TopLevel.GetTopLevel(key)?.RenderScaling ?? 1;
        var bubbleScaling = TopLevel.GetTopLevel(bubble)?.RenderScaling ?? 1;
        var keyCenter = mark.PointToScreen(new Point(mark.Bounds.Width / 2, 0)).X / keyScaling;
        var keyTop = key.PointToScreen(new Point(0, 0)).Y / keyScaling;
        var origin = bubble.PointToScreen(new Point(0, 0));
        var below = origin.Y / bubbleScaling >= keyTop;
        up.IsVisible = below;
        down.IsVisible = !below;
        var left = Math.Clamp(keyCenter - origin.X / bubbleScaling - 8, 12, Math.Max(12, bubble.Bounds.Width - 28));
        up.Margin = new Thickness(left, 0, 0, -1);
        down.Margin = new Thickness(left, -1, 0, 0);
    }, DispatcherPriority.Loaded);


    /// <summary>Громкость микрофона, к которой вернуться после выключения.</summary>
    private double _gainBeforeMute = 1;

    /// <summary>
    /// «Микрофон»: выключить — и ползунок уходит в ноль, как у «Собеседника»;
    /// включить — прежняя громкость. Раньше ползунок стоял на месте, и было
    /// непонятно, выключен ли микрофон.
    /// </summary>
    private void OnMicrophoneClick(object? sender, RoutedEventArgs e)
    {
        var audio = Model.Audio;
        if (!Model.IsMicrophoneMuted)
        {
            if (audio.MicrophoneGain > 0.001) { _gainBeforeMute = audio.MicrophoneGain; }
            Model.ToggleMicrophone?.Execute(null);
            if (Model.IsMicrophoneMuted) { audio.MicrophoneGain = 0; }
        }
        else
        {
            Model.ToggleMicrophone?.Execute(null);
            if (!Model.IsMicrophoneMuted && audio.MicrophoneGain <= 0.001) { audio.MicrophoneGain = _gainBeforeMute > 0.001 ? _gainBeforeMute : 1; }
        }

        if (sender is ToggleButton key) { key.SetCurrentValue(ToggleButton.IsCheckedProperty, Model.IsMicrophoneMuted); }
    }

    /// <summary>Удержание — с подтверждением; снять удержание — сразу.</summary>
    private void OnHoldClick(object? sender, RoutedEventArgs e)
    {
        HoldKey.SetCurrentValue(ToggleButton.IsCheckedProperty, Model.IsOnHold);
        if (Model.IsOnHold) { Model.ToggleHold?.Execute(null); return; }
        Confirm(HoldKey, "pause.fill", LinuxStrings.Get("PanelConfirmHold"), LinuxStrings.Get("PanelConfirmHoldAction"), () => Model.ToggleHold?.Execute(null));
    }

    private void OnConferenceClick(object? sender, RoutedEventArgs e)
    {
        ConferenceKey.SetCurrentValue(ToggleButton.IsCheckedProperty, Model.IsConferenceStarted);
        Confirm(ConferenceKey, "person.3.fill", LinuxStrings.Get("PanelConfirmConference"), LinuxStrings.Get("PanelConfirmConferenceAction"), () => Model.StartConference?.Execute(null));
    }

    /// <summary>Окно перевода закрыли щелчком мимо — перевод отменён.</summary>
    private void OnTransferPopupClosed(object? sender, EventArgs e)
    {
        if (Model.IsTransferEntryVisible && !Model.IsTransferring)
        {
            Model.CancelTransferEntry();
        }
    }

    private void OnTransferFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Model.CancelTransferEntry(); e.Handled = true; }
        else if (e.Key == Key.Enter && Model.HasTransferNumber && Model.Transfer?.CanExecute(null) == true) { Model.Transfer.Execute(null); e.Handled = true; }
    }

    /// <summary>Громкость собеседника, к которой вернуть звук после выключения.</summary>
    private double _peerVolumeBeforeMute = 1;

    /// <summary>«Собеседник»: звук в ноль — и обратно к прежней громкости.</summary>
    private void OnPeerMuteClick(object? sender, RoutedEventArgs e)
    {
        var audio = Model.Audio;
        if (audio.PlaybackVolume > 0.001)
        {
            _peerVolumeBeforeMute = audio.PlaybackVolume;
            audio.PlaybackVolume = 0;
        }
        else
        {
            audio.PlaybackVolume = _peerVolumeBeforeMute > 0.001 ? _peerVolumeBeforeMute : 1;
        }
    }
}
