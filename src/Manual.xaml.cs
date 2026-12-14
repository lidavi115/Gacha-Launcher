namespace GachaLauncher;

partial class Manual : Window
{
    internal Manual()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Dark(this);
        Loaded += (_, _) => Guide.Focus();
    }
}
