using CommunityToolkit.Mvvm.ComponentModel;


namespace MaksIT.ClusterConsole.UI.ViewModels.Cluster;

public partial class LonghornDetachViewModel : ObservableObject {
  public LonghornDetachViewModel(IReadOnlyList<string> volumeNames, string notice, bool releaseForCsi = false) {
    VolumeNames = string.Join(", ", volumeNames);
    Notice = notice;
    ReleaseForCsi = releaseForCsi;
  }

  public string VolumeNames { get; }

  public string Notice { get; }

  public bool ShowNotice => !string.IsNullOrWhiteSpace(Notice);

  public bool ReleaseForCsi { get; }

  public bool ShowForceDetach => !ReleaseForCsi;

  public string Title => ReleaseForCsi ? "Release for CSI" : "Detach volume";

  public string Heading => ReleaseForCsi ? "Release for CSI" : "Detach volume";

  public string Hint => ReleaseForCsi
    ? "Clears longhorn-ui / longhorn-api tickets only. CSI tickets stay so Kubernetes can attach the volume to the pod's node."
    : "Force drops every attachment ticket, including one Kubernetes created. Use it when a degraded leftover stays attached after a normal detach.";

  [ObservableProperty]
  private bool forceDetach;
}
