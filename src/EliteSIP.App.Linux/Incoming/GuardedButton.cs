using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using EliteSIP.Platform.Linux;

namespace EliteSIP.App.Incoming;

/// <summary>
/// Цель приёма вызова: кнопка, которой нет для средств доступности.
/// </summary>
///
/// <remarks>
/// <para>
/// Аналог <c>AutomationProperties.IsOffscreenBehavior</c> Windows-версии, но
/// жёстче, потому что мягкого способа здесь нет. В Avalonia 12 мост AT-SPI
/// работает всегда, даже при выключенной доступности рабочего стола, и
/// <c>AccessibilityView="Raw"</c> не учитывает: кнопка «Ответить» видна как
/// <c>push button</c> с действием <c>click</c>, и любой скрипт сеанса
/// (<c>pyatspi</c>, <c>doAction(0)</c>) нажимал её, не тронув мыши, — это
/// проверено на живом окне 22 октября 2026.
/// </para>
/// <para>
/// <see cref="NoneAutomationPeer"/> не отдаёт ни роли, ни действия: в дереве
/// AT-SPI остаётся безымянная панель, которую нельзя нажать. «Отклонить»
/// остаётся обычной кнопкой — отказаться от вызова можно и без мыши.
/// </para>
/// </remarks>
public sealed class GuardedButton : Button
{
    private (IPointer Pointer, MouseEdge Edge)? _down;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _down = e.Pointer.Type == PointerType.Mouse && e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed
            ? (e.Pointer, Edge(e)) : null;
        base.OnPointerPressed(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _down = null;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var down = _down;
        _down = null;
        if (down is not { } held || held.Pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left
            || CommandParameter is not string { Length: 1 } digit || TopLevel.GetTopLevel(this) is not IncomingCallWindow window)
        {
            base.OnPointerReleased(e);
            return;
        }

        // Button executes its command synchronously inside the release handler.
        window.ReleasingTarget = (digit[0], new MouseGesture(held.Edge, (uint)e.Timestamp));
        try { base.OnPointerReleased(e); }
        finally { window.ReleasingTarget = null; }
    }

    private MouseEdge Edge(PointerEventArgs e)
    {
        var pixel = this.PointToScreen(e.GetPosition(this));
        return new MouseEdge((uint)e.Timestamp, pixel.X, pixel.Y);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    protected override AutomationPeer OnCreateAutomationPeer() => new NoneAutomationPeer(this);
}
