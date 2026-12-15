namespace VoiceBridge.Client;

internal sealed class TranscriptItem
{
    public string ReqId { get; }
    public string Channel { get; }
    public string Ts { get; } = DateTime.Now.ToString("HH:mm:ss");
    public string SrcText { get; set; } = "";
    public string TrgText { get; set; } = "";
    public string SrcLang { get; set; } = "";
    public string TrgLang { get; set; } = "";
    public string Status { get; set; } = "asr";
    public bool TtsPlayed { get; set; }
    public string? TargetDeviceName { get; set; }
    public Dictionary<string, int> ElapsedMs { get; } = new();
    public string? Error { get; set; }

    public TranscriptItem(string request, string channel) => (ReqId, Channel) = (request, channel);
}

internal sealed record AppAlert(string Level, string Code, string? Channel, string Message);
