using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using BmsSkins.Core;
namespace BmsSkinInstaller;

/// <summary>One slot of the rotary on a contact sheet.</summary>
public sealed class SkinTile : INotifyPropertyChanged
{
    private ImageSource? _image;
    public required int Slot { get; init; }
    public required string Name { get; init; }
    public bool Empty { get; init; }
    /// <summary>The skin the user is about to hand to squadrons; stands out until it is used.</summary>
    public bool Marked { get; init; }
    public string Number => (Slot + 1).ToString();
    public double Strength => Empty ? 0.3 : 1;
    public string Label => Name.Length == 0 ? $"Skin {Number}" : $"Skin {Number}, {Name}";
    public ImageSource? Image { get => _image; set { _image = value; PropertyChanged?.Invoke(this, new(nameof(Image))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A drop-down of skins with their pictures, so nobody has to remember what "skin 7" was.</summary>
public sealed class SkinCombo : ComboBox
{
    public SkinCombo(Workspace ws, ModelFolder m, int? except)
    {
        SetResourceReference(StyleProperty, typeof(ComboBox));
        ItemTemplate = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><StackPanel Orientation="Horizontal"><Border Background="{DynamicResource Backdrop}" Width="58" Height="40"><Image Source="{Binding Image}" Stretch="Uniform" Margin="2" RenderOptions.BitmapScalingMode="HighQuality"/></Border><TextBlock Text="{Binding Label}" VerticalAlignment="Center" Margin="10,0,0,0"/></StackPanel></DataTemplate>
            """);
        var st = ws.Editor.StateOf(m);
        var tiles = Enumerable.Range(0, m.SetCount).Where(i => i != except && st?.Slot(i)?.StandIn == null).Select(i => new SkinTile { Slot = i, Name = ws.SkinName(st, i) }).ToList();
        ItemsSource = tiles; SelectedIndex = 0; MaxDropDownHeight = 340;
        foreach (var t in tiles) _ = Fill(t);
        async Task Fill(SkinTile t) => t.Image = await ws.SkinImage(m, t.Slot, 96);
    }
    public int Slot => ((SkinTile)SelectedItem).Slot;
}

/// <summary>The skins of one aircraft side by side in rotary order.</summary>
public sealed class SkinSheet : ListBox
{
    private int _load;

    public SkinSheet()
    {
        SetResourceReference(StyleProperty, typeof(ListBox)); SetResourceReference(BackgroundProperty, "Surround");
        const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
        ItemsPanel = (ItemsPanelTemplate)XamlReader.Parse($"<ItemsPanelTemplate {ns}><WrapPanel/></ItemsPanelTemplate>");
        ItemTemplate = (DataTemplate)XamlReader.Parse($"""
            <DataTemplate {ns}><StackPanel Width="{"{Binding TileWidth, RelativeSource={RelativeSource AncestorType=ListBox}}"}">
              <Border Background="{"{DynamicResource Backdrop}"}" Height="{"{Binding TileHeight, RelativeSource={RelativeSource AncestorType=ListBox}}"}"><Image Source="{"{Binding Image}"}" Opacity="{"{Binding Strength}"}" Stretch="Uniform" Margin="4" RenderOptions.BitmapScalingMode="HighQuality"/></Border>
              <DockPanel Margin="2,3,2,1" ToolTip="{"{Binding Label}"}"><Border DockPanel.Dock="Left" x:Name="tag" Margin="0,0,7,0"><TextBlock x:Name="no" Text="{"{Binding Number}"}" FontWeight="Bold"/></Border><TextBlock Text="{"{Binding Name}"}" Foreground="#B8B8B8" TextTrimming="CharacterEllipsis"/></DockPanel>
            </StackPanel><DataTemplate.Triggers><DataTrigger Binding="{"{Binding Marked}"}" Value="True"><Setter TargetName="tag" Property="Background" Value="#ECECEC"/><Setter TargetName="tag" Property="Padding" Value="5,0"/><Setter TargetName="no" Property="Foreground" Value="#1C1C1C"/></DataTrigger></DataTemplate.Triggers></DataTemplate>
            """);
        // Selection is a frame, so it never covers or tints the paint.
        ItemContainerStyle = (Style)XamlReader.Parse($"""
            <Style {ns} TargetType="ListBoxItem"><Setter Property="FocusVisualStyle" Value="{"{x:Null}"}"/><Setter Property="AutomationProperties.Name" Value="{"{Binding Label}"}"/>
              <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ListBoxItem"><Border x:Name="b" BorderThickness="2" BorderBrush="Transparent" Padding="1" Background="Transparent"><ContentPresenter/></Border>
                <ControlTemplate.Triggers><Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="BorderBrush" Value="#5C5C5C"/></Trigger><Trigger Property="IsSelected" Value="True"><Setter TargetName="b" Property="BorderBrush" Value="#ECECEC"/></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>
            """);
    }

    public const double Smallest = 90, Largest = 480, Usual = 156;
    public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(nameof(TileWidth), typeof(double), typeof(SkinSheet),
        new FrameworkPropertyMetadata(Usual, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((SkinSheet)d).Resized((double)e.NewValue)));
    public static readonly DependencyProperty TileHeightProperty = DependencyProperty.Register(nameof(TileHeight), typeof(double), typeof(SkinSheet), new PropertyMetadata(Math.Floor(Usual * 0.83)));
    /// <summary>Picture size, chosen by the user. The sheet scrolls when the skins do not all fit.</summary>
    public double TileWidth { get => (double)GetValue(TileWidthProperty); set => SetValue(TileWidthProperty, value); }
    public double TileHeight { get => (double)GetValue(TileHeightProperty); private set => SetValue(TileHeightProperty, value); }

    private void Resized(double width)
    {
        TileHeight = Math.Floor(width * 0.83);
        // Keep the selected skin on screen while the rows reflow.
        if (SelectedItem != null) Dispatcher.BeginInvoke(() => { if (SelectedItem != null) ScrollIntoView(SelectedItem); }, System.Windows.Threading.DispatcherPriority.Background);
    }

    protected override void OnPreviewMouseWheel(System.Windows.Input.MouseWheelEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control) { TileWidth = Math.Clamp(Math.Round(TileWidth * (e.Delta > 0 ? 1.1 : 1 / 1.1)), Smallest, Largest); e.Handled = true; }
        base.OnPreviewMouseWheel(e);
    }

    public SkinTile? Current => SelectedItem as SkinTile;

    /// <summary>Lists the skins at once and fills in the pictures as they are ready.</summary>
    public async Task Show(Workspace ws, ModelFolder? m, int? select, bool withEmpty, int? marked = null)
    {
        int mine = ++_load;
        if (m == null || m.CannotEditReason != null) { ItemsSource = null; return; }
        var st = ws.Editor.StateOf(m);
        var tiles = Enumerable.Range(0, m.SetCount).Select(i => new SkinTile { Slot = i, Name = ws.SkinName(st, i), Empty = st?.Slot(i)?.StandIn != null, Marked = i == marked }).Where(t => withEmpty || !t.Empty).ToList();
        ItemsSource = tiles; SelectedItem = tiles.FirstOrDefault(t => t.Slot == select);
        // A change nobody can see is a change nobody notices.
        if ((SelectedItem ?? tiles.FirstOrDefault(t => t.Marked)) is { } show) _ = Dispatcher.BeginInvoke(() => { if (mine == _load) ScrollIntoView(show); }, System.Windows.Threading.DispatcherPriority.Background);
        await Task.WhenAll(tiles.Select(async t => { var b = await ws.SkinImage(m, t.Slot, 512); if (mine == _load) t.Image = b; }));
    }
}
