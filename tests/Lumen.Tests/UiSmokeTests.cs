using System.Text;
using System.Windows;
using Lumen.Models;
using Lumen.Serial;
using Lumen.Services;
using Lumen.Terminal;
using Xunit;

namespace Lumen.Tests;

/// <summary>XAML smoke test: load every overlay view so broken resources or bindings fail here.</summary>
public sealed class UiSmokeTests
{
    [Fact]
    public void Xaml_Views_Load()
    {
        Exception? uiError = null;
        var uiThread = new Thread(() =>
        {
            try
            {
                var app = new Application();
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Lumen;component/Themes/Colors.xaml")
                });
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Lumen;component/Themes/Controls.xaml")
                });

                _ = new Lumen.Views.SendBytesView(Encoding.UTF8, connected: true);
                _ = new Lumen.Views.SettingsView(new AppSettings());
                _ = new Lumen.Views.SessionEditorView(
                    SessionProfile.CreateDefault(), new List<SerialPortInfo>(), isNew: true);
                _ = new Lumen.Views.NamedPipeConnectView();
                _ = new Lumen.Views.AutomationView(SessionProfile.CreateDefault());
                _ = new Lumen.MainWindow(new AppSettings(), new SessionStore(TestTemp.NewFile("sessions", ".json")), Array.Empty<string>());
                using (var demoSpan = new TerminalSession(
                           SessionProfile.CreateDefault("ui transfer", "ui"), new DemoTransport(), new AppSettings()))
                {
                    _ = new Lumen.Views.FileTransferView(demoSpan, connected: true);
                }

                _ = new Lumen.Controls.HexView();
                app.Shutdown();
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
        })
        {
            // A hung WPF load must not keep the test host alive after the timeout below.
            IsBackground = true
        };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        if (!uiThread.Join(TimeSpan.FromSeconds(20)))
        {
            Assert.Fail("xaml views load: UI thread timed out");
        }

        Assert.True(uiError is null, $"xaml views load: {uiError}");
    }
}
