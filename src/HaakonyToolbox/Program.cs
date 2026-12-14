using HaakonyToolbox.Transcription;

namespace HaakonyToolbox;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // The same exe doubles as the speech worker process (see SpeechWorker).
        if (args.Length > 0 && args[0] == SpeechWorker.Argument)
            return SpeechWorker.Run(args[1..]);
        if (args.Length > 0 && args[0] == Assistant.AssistantWorker.Argument)
            return Assistant.AssistantWorker.Run(args[1..]);

        using var mutex = new Mutex(initiallyOwned: true, @"Local\HaakonyToolbox.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Already running (it lives in the tray): launching it again opens its Settings.
            MessageWindow.SignalRunningInstance();
            return 0;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        ApplicationConfiguration.Initialize();
        Ui.Theme.Initialize();
        Application.Run(new TrayContext());
        return 0;
    }
}
