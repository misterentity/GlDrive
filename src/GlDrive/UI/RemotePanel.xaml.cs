using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GlDrive.Services.Remote;
using QRCoder;

namespace GlDrive.UI;

public partial class RemotePanel : UserControl
{
    private RemoteHost? host;
    private string? pending;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(10) };
    public RemotePanel()
    {
        InitializeComponent();
        timer.Tick += (_,_) => ClearOffer();
    }
    private void Open(object sender, RoutedEventArgs e)
    {
        host = (Application.Current as App)?.Remote;
        if (host == null) { Status.Text = "Remote access is unavailable in this session."; IsEnabled = false; return; }
        var saved = host.State.Options;
        Switch.IsChecked = saved.Enabled;
        Port.Text = saved.Port.ToString();
        Minutes.Text = saved.UnlockMinutes.ToString();
        Lan.IsChecked = saved.LanAddress != null;
        Address.ItemsSource = BindingAddress.Interfaces().Where(i => BindingAddress.Lan.Any(n => n.Contains(i.Ip)))
            .Select(i=>i.Ip.ToString()).Distinct().ToArray();
        if (saved.LanAddress != null) Address.SelectedItem = saved.LanAddress;
        else Address.SelectedIndex = 0;
        Custom.Text = string.Join(Environment.NewLine, saved.CustomEndpoints ?? []);
        host.Updated += Refresh;
        Render();
    }
    private void Close(object sender, RoutedEventArgs e)
    {
        ClearOffer();
        if (host != null) host.Updated -= Refresh;
        host = null;
    }
    private void Refresh() => Dispatcher.InvokeAsync(Render);
    private void Render()
    {
        if (host == null) return;
        var addresses = host.Endpoints;
        var tail = BindingAddress.Interfaces().Where(n=>n.Tailscale).Select(n=>n.Ip.ToString()).ToArray();
        Status.Text = "Tailscale  " + (tail.Length > 0 ? string.Join(", ",tail) : "No connected adapter detected") + "\n" +
            (host.State.Options.Enabled ? addresses.Length == 0 ? "Waiting for a private network" : string.Join("\n",addresses) : "Remote access is off") +
            (host.Fault == null ? "" : "\n" + host.Fault);
        PairButton.IsEnabled = addresses.Length > 0;
        Devices.Children.Clear();
        foreach (var device in host.State.Devices)
        {
            if (pending == device.Id) { ClearOffer(); Notice.Text = "Paired " + device.Name; }
            var row = new DockPanel { Margin = new Thickness(0,6,0,6) };
            void Action(string label, bool? scope)
            {
                var button = new Button { Content=label, Padding=new Thickness(9,4,9,4), Margin=new Thickness(6,0,0,0) };
                button.Click += (_,_) => {
                    if (Confirm(label + " for " + device.Name + "? This disconnects the current session."))
                        Try(() => host?.Edit(device.Id,scope));
                };
                DockPanel.SetDock(button,Dock.Right);
                row.Children.Add(button);
            }
            Action("Revoke",null);
            Action(device.Limited ? "Grant full access" : "Limit access",!device.Limited);
            row.Children.Add(new TextBlock { TextWrapping=TextWrapping.Wrap,
                Text=$"{device.Name}  ·  {(device.Limited ? "Limited" : "Full access")}\nPaired {device.Paired.LocalDateTime:g}  ·  Last seen {device.LastSeen.LocalDateTime:g}  ·  {device.Address}" });
            Devices.Children.Add(row);
        }
        if (Devices.Children.Count == 0) Devices.Children.Add(new TextBlock { Text = "No devices paired." });
    }
    private bool Confirm(string message) => MessageBox.Show(Window.GetWindow(this),message,"GlDrive Remote",
        MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No) == MessageBoxResult.Yes;
    private void Try(Action action)
    {
        Notice.Text = "";
        try { action(); }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }
    private void Apply(object sender,RoutedEventArgs e) => Try(() => {
        var previous = host!.State.Options;
        var options = Switch.IsChecked != true ? previous with { Enabled=false } :
            new RemoteOptions(true,int.Parse(Port.Text),
                Lan.IsChecked == true ? Address.SelectedItem as string ?? throw new ArgumentException("Choose a LAN address.") : null,
                Custom.Text.Split('\n',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),int.Parse(Minutes.Text));
        ClearOffer();
        host.Apply(options);
        Notice.Text = "Remote settings saved.";
        if (previous.Enabled || options.Enabled)
            RemoteFirewall.Update(host.Bindings,options.Port);
    });
    private void Reset(object sender,RoutedEventArgs e)
    {
        if (Confirm("Replace this PC’s key and revoke every phone? All devices will need to pair again."))
            Try(() => { ClearOffer(); host!.Apply(host.State.Options,true); });
    }
    private void Pair(object sender,RoutedEventArgs e) => Try(() => {
        ClearOffer();
        var offer = host!.State.CreateOffer(host.Endpoints,Limited.IsChecked == true);
        pending = offer.Id;
        timer.Start();
        using var stream = new MemoryStream(PngByteQRCodeHelper.GetQRCode(offer.Link,QRCodeGenerator.ECCLevel.M,6));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        Code.Source = bitmap;
        Link.Text = offer.Link;
        Offer.Visibility = Visibility.Visible;
        Offer.BringIntoView();
    });
    private void Cancel(object sender,RoutedEventArgs e) => ClearOffer();
    private void ClearOffer()
    {
        timer.Stop();
        if (pending != null) host?.State.CancelOffer(pending);
        pending = null;
        Offer.Visibility = Visibility.Collapsed;
        Code.Source = null;
        Link.Clear();
    }
}
