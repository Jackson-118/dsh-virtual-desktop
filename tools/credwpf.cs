// credwpf.cs — DSH 虚拟桌面登录框（WPF，真圆角 + 软阴影，无锯齿）
// 校验 LogonUser；错误 1326 内联提示“密码不正确”，不关窗。
// 结果写 %TEMP%\vd\auth.json 供 DSH 判断认证状态。
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

static class Program
{
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool LogonUser(string user, string domain, string pwd, int type, int provider, out IntPtr token);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static string Dir = Path.Combine(Path.GetTempPath(), "vd");
    static string AuthFile = Path.Combine(Dir, "auth.json");

    static void WriteState(bool ok, string reason)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string json = "{\"authenticated\":" + (ok ? "true" : "false") +
                          ",\"user\":\"" + Environment.UserName + "\"" +
                          ",\"reason\":\"" + reason + "\"" +
                          ",\"at\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\"}";
            File.WriteAllText(AuthFile, json, Encoding.UTF8);
        }
        catch { }
    }

    const string Xaml = @"
<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
        xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
        WindowStyle='None' AllowsTransparency='True' Background='Transparent'
        Width='444' Height='396' WindowStartupLocation='CenterScreen' Topmost='True'
        ResizeMode='NoResize' FontFamily='Microsoft YaHei UI' FontSize='13'
        UseLayoutRounding='True' TextOptions.TextFormattingMode='Ideal'
        TextOptions.TextRenderingMode='ClearType'>
  <Window.Resources>
    <Style x:Key='Input' TargetType='TextBox'>
      <Setter Property='Height' Value='44'/>
      <Setter Property='BorderThickness' Value='0'/>
      <Setter Property='Background' Value='Transparent'/>
      <Setter Property='VerticalContentAlignment' Value='Center'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='TextBox'>
            <Border x:Name='bd' CornerRadius='10' BorderBrush='#C6C6C6' BorderThickness='1' Background='White' SnapsToDevicePixels='True'>
              <ScrollViewer x:Name='PART_ContentHost' Margin='12,0' VerticalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsKeyboardFocusWithin' Value='True'>
                <Setter TargetName='bd' Property='BorderBrush' Value='#111111'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='Pwd' TargetType='PasswordBox'>
      <Setter Property='Height' Value='44'/>
      <Setter Property='BorderThickness' Value='0'/>
      <Setter Property='Background' Value='Transparent'/>
      <Setter Property='VerticalContentAlignment' Value='Center'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='PasswordBox'>
            <Border x:Name='bd' CornerRadius='10' BorderBrush='#C6C6C6' BorderThickness='1' Background='White' SnapsToDevicePixels='True'>
              <ScrollViewer x:Name='PART_ContentHost' Margin='12,0' VerticalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsKeyboardFocusWithin' Value='True'>
                <Setter TargetName='bd' Property='BorderBrush' Value='#111111'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style x:Key='Btn' TargetType='Button'>
      <Setter Property='Height' Value='44'/>
      <Setter Property='Cursor' Value='Hand'/>
      <Setter Property='FontSize' Value='14'/>
      <Setter Property='FontWeight' Value='Bold'/>
      <Setter Property='Foreground' Value='#111111'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Button'>
            <Border x:Name='bd' CornerRadius='12' BorderBrush='#111111' BorderThickness='1.2' Background='White'>
              <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsMouseOver' Value='True'>
                <Setter TargetName='bd' Property='Background' Value='#111111'/>
                <Setter Property='Foreground' Value='White'/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Window.Resources>

  <Grid Margin='12'>
    <Border CornerRadius='16' Background='White'>
      <Border.Effect>
        <DropShadowEffect BlurRadius='22' ShadowDepth='2' Direction='270' Opacity='0.16' Color='#000000'/>
      </Border.Effect>
      <Grid Margin='28,20,28,22'>
        <Grid.RowDefinitions>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='Auto'/>
          <RowDefinition Height='*'/>
          <RowDefinition Height='Auto'/>
        </Grid.RowDefinitions>

        <Grid Grid.Row='0'>
          <TextBlock Text='DSH 虚拟桌面' FontSize='22' FontWeight='Bold' Foreground='#111111' VerticalAlignment='Center'/>
          <TextBlock x:Name='CloseBtn' Text='✕' FontSize='14' Foreground='#9A9A9A' HorizontalAlignment='Right' VerticalAlignment='Top' Cursor='Hand' Margin='0,2,0,0'/>
        </Grid>

        <TextBlock Grid.Row='1' Text='登录一次，之后自动进入' Foreground='#828282' Margin='0,6,0,0'/>

        <TextBlock Grid.Row='2' Text='用户名' Foreground='#5A5A5A' Margin='0,18,0,6'/>
        <TextBox  Grid.Row='3' x:Name='UserBox' Style='{StaticResource Input}'/>

        <TextBlock Grid.Row='4' Text='开机密码' Foreground='#5A5A5A' Margin='0,14,0,6'/>
        <PasswordBox Grid.Row='5' x:Name='PwdBox' Style='{StaticResource Pwd}'/>

        <StackPanel Grid.Row='6' x:Name='CapsHint' Orientation='Horizontal' Margin='2,8,0,0' Visibility='Collapsed'>
          <Border Background='#FFF4E5' BorderBrush='#E8B776' BorderThickness='1' CornerRadius='4' Padding='5,1,5,1' VerticalAlignment='Center'>
            <TextBlock Text='CAPS' FontSize='9' FontWeight='Bold' Foreground='#9A5B00'/>
          </Border>
          <TextBlock Text='大写锁定已开启，密码区分大小写' FontSize='12' Foreground='#B26A00' Margin='7,0,0,0' VerticalAlignment='Center'/>
        </StackPanel>

        <TextBlock Grid.Row='7' x:Name='ErrText' Text='' Foreground='#D93025' Margin='2,7,0,0' Height='18'/>

        <Button Grid.Row='9' x:Name='OkBtn' Content='保存并继续' Style='{StaticResource Btn}'/>
      </Grid>
    </Border>
  </Grid>
</Window>";

    [STAThread]
    static void Main()
    {
        var app = new Application();
        var win = (Window)XamlReader.Parse(Xaml);

        var user = (TextBox)win.FindName("UserBox");
        var pwd = (PasswordBox)win.FindName("PwdBox");
        var err = (TextBlock)win.FindName("ErrText");
        var ok = (Button)win.FindName("OkBtn");
        var close = (TextBlock)win.FindName("CloseBtn");
        var caps = (System.Windows.FrameworkElement)win.FindName("CapsHint");

        // 大写锁定提示：只跟随 CapsLock 状态，不影响布局（占用预留行，切换时不跳动）
        var capsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        capsTimer.Tick += (s2, e2) =>
        {
            bool on = false;
            try { on = Keyboard.IsKeyToggled(Key.CapsLock); } catch { }
            caps.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        };
        capsTimer.Start();

        user.Text = Environment.UserName;
        bool saved = false;

        close.MouseLeftButtonUp += (s, e) => { WriteState(false, "cancelled"); win.Close(); };

        ok.Click += (s, e) =>
        {
            err.Text = "";
            string u = user.Text.Trim(), p = pwd.Password;
            if (u.Length == 0) { err.Text = "请填写用户名"; return; }
            if (p.Length == 0) { err.Text = "请填写开机密码"; return; }

            IntPtr tok;
            bool good = LogonUser(u, ".", p, 8, 0, out tok);
            int code = Marshal.GetLastWin32Error();
            if (good) CloseHandle(tok);

            if (!good && code == 1326)
            {
                err.Text = "密码不正确，请重新输入";
                pwd.Clear();
                pwd.Focus();
                WriteState(false, "wrong-password");
                return;
            }

            foreach (var t in new[] { "TERMSRV/localhost", "TERMSRV/127.0.0.1", "TERMSRV/" + Environment.MachineName })
            {
                var psi = new ProcessStartInfo("cmdkey.exe", "/generic:" + t + " /user:" + u + " /pass:" + p)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                try { var pr = Process.Start(psi); pr.WaitForExit(5000); } catch { }
            }

            WriteState(true, good ? "verified" : "stored-unverified-" + code);
            saved = true;
            win.Close();
        };

        // 拖动 + 快捷键
        win.MouseLeftButtonDown += (s, e) => { try { win.DragMove(); } catch { } };
        win.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape) { WriteState(false, "cancelled"); win.Close(); }
            if (e.Key == Key.Enter) { ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        };
        win.Closed += (s, e) => { if (!saved) WriteState(false, "cancelled"); };

        win.Loaded += (s, e) => { pwd.Focus(); };
        app.Run(win);
    }
}
