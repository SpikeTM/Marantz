namespace MarantzDesktopControl.Models;

public sealed class ReceiverProfile
{
    public string Name { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string MainZoneName { get; set; } = "MAIN ZONE";
    public string Zone2Name { get; set; } = "ZONE2";

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? IpAddress : Name;
}
