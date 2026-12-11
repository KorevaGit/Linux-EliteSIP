namespace EliteSIP.App.Tests;

public sealed class SessionEndTests
{
    /// <summary>
    /// Клиент XSMP Avalonia отвечал на выключение отменой: панель не закрывается,
    /// а прячется в трей. cinnamon-session 6.0 (Mint 21.3) после этого молча
    /// возвращался в сеанс. Живая проверка — tools/mint21-shutdown/check.sh.
    /// </summary>
    [Fact]
    public void X11_session_management_is_off_so_the_panel_cannot_cancel_shutdown()
        => Assert.False(Program.X11Options().EnableSessionManagement);
}
