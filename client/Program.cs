namespace VoiceBridge.Client;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        try
        {
            using var main = new MainForm();
            Application.Run(main);
        }
        catch (Exception error)
        {
            MessageBox.Show($"VoiceBridge 启动失败。\n\n{error.Message}", "VoiceBridge",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
