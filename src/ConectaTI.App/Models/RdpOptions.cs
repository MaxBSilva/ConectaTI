using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using ConectaTI.App.Services;

namespace ConectaTI.App.Models;

public partial class RdpOptions : ObservableObject
{
    [ObservableProperty] private string _gatewayHostname = "";
    [ObservableProperty] private int _gatewayUsageMethod = 2;
    [ObservableProperty] private int _gatewayCredentialsSource = 4;
    [ObservableProperty] private int _gatewayProfileUsageMethod = 1;
    [ObservableProperty] private bool _promptCredentialOnce = true;
    [ObservableProperty] private string _additionalProperties = "";
    [ObservableProperty] private string _originalContent = "";

    partial void OnAdditionalPropertiesChanged(string value)
    {
        OnPropertyChanged(nameof(RedirectClipboard));
        OnPropertyChanged(nameof(RedirectDrives));
        OnPropertyChanged(nameof(RedirectPrinters));
        OnPropertyChanged(nameof(PinConnectionBar));
    }

    [JsonIgnore]
    public bool RedirectClipboard
    {
        get => RdpFileService.GetBoolAdditionalProperty(AdditionalProperties, "redirectclipboard", defaultValue: true);
        set => UpdateAdditionalProperty(props =>
        {
            if (value)
            {
                if (props.ContainsKey("redirectclipboard"))
                    props["redirectclipboard"] = new("i", "1");
            }
            else
            {
                props["redirectclipboard"] = new("i", "0");
            }
        });
    }

    [JsonIgnore]
    public bool RedirectDrives
    {
        get
        {
            var props = RdpFileService.TryParseSafe(AdditionalProperties);
            if (props.TryGetValue("drivestoredirect", out var dtr) && !string.IsNullOrWhiteSpace(dtr.Value))
                return true;
            return props.TryGetValue("redirectdrives", out var rd) && rd.Type == "i" && rd.Value == "1";
        }
        set => UpdateAdditionalProperty(props =>
        {
            if (value)
            {
                props["drivestoredirect"] = new("s", "*");
                props["redirectdrives"] = new("i", "1");
            }
            else
            {
                props.Remove("drivestoredirect");
                props.Remove("redirectdrives");
            }
        });
    }

    [JsonIgnore]
    public bool RedirectPrinters
    {
        get => RdpFileService.GetBoolAdditionalProperty(AdditionalProperties, "redirectprinters", defaultValue: false);
        set => UpdateAdditionalProperty(props =>
        {
            if (value)
                props["redirectprinters"] = new("i", "1");
            else
                props.Remove("redirectprinters");
        });
    }

    [JsonIgnore]
    public bool PinConnectionBar
    {
        get => RdpFileService.GetBoolAdditionalProperty(AdditionalProperties, "pinconnectionbar", defaultValue: false);
        set => UpdateAdditionalProperty(props =>
        {
            if (value)
                props["pinconnectionbar"] = new("i", "1");
            else
                props.Remove("pinconnectionbar");
        });
    }

    private void UpdateAdditionalProperty(Action<Dictionary<string, RdpProperty>> mutate)
    {
        var props = RdpFileService.TryParseSafe(AdditionalProperties);
        mutate(props);
        var serialized = props.Count == 0 ? string.Empty : RdpFileService.Serialize(props);
        if (!string.Equals(AdditionalProperties, serialized, StringComparison.Ordinal))
        {
            AdditionalProperties = serialized;
        }
    }

    public RdpOptions Clone() => JsonSerializer.Deserialize<RdpOptions>(JsonSerializer.Serialize(this))!;
    public bool SameValues(RdpOptions other) => JsonSerializer.Serialize(this) == JsonSerializer.Serialize(other);
}
