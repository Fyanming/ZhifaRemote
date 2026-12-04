namespace RemoteDesk.App.Themes;

/// <summary>
/// 控制中心里「发送组合键」的选项。
///
/// 这些组合键在远程场景里几乎是必需的：Ctrl+Alt+Del 被本地系统截获，
/// 全屏应用会用 Alt+Tab 抢焦点，Win 键直接打开本机开始菜单。
/// 所以由远端主动「合成」一次按键下发，而不是指望本地能透传。
/// </summary>
public enum KeyCombo
{
    CtrlAltDel,
    AltTab,
    Win,
    Esc,
}
