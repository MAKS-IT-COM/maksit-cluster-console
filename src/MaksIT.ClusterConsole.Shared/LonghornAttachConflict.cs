using System.Text.Json.Nodes;


namespace MaksIT.ClusterConsole.Shared;

/// <summary>
/// Detects a stale Longhorn UI/API attachment ticket holding a volume on the wrong node
/// while CSI or a pod needs another node (typical after a node crash with a leftover Attach).
/// </summary>
public static class LonghornAttachConflict {
  public const string CsiAttacherType = "csi-attacher";
  public const string LonghornUiTicketId = "longhorn-ui";
  public const string LonghornApiType = "longhorn-api";

  public static IReadOnlyList<ClusterIssue> Issues(
    IEnumerable<JsonObject> volumes,
    IEnumerable<JsonObject> attachments,
    IEnumerable<JsonObject> pods,
    IEnumerable<JsonObject>? events = null,
    DateTimeOffset? utcNow = null) {
    var now = utcNow ?? DateTimeOffset.UtcNow;
    var attachmentByName = attachments
      .Select(item => (Name: JsonPath.Name(item), Item: item))
      .Where(pair => !string.IsNullOrWhiteSpace(pair.Name))
      .GroupBy(pair => pair.Name, StringComparer.Ordinal)
      .ToDictionary(group => group.Key, group => group.First().Item, StringComparer.Ordinal);
    var failedAttachPods = FailedAttachPods(events);
    var issues = new List<ClusterIssue>();

    foreach (var volume in volumes) {
      var name = JsonPath.Name(volume);

      if (string.IsNullOrWhiteSpace(name))
        continue;

      attachmentByName.TryGetValue(name, out var attachment);
      var tickets = ParseTickets(attachment);
      var nonCsi = tickets.Where(ticket => !ticket.IsCsi).ToList();

      if (nonCsi.Count == 0)
        continue;

      var csi = tickets.Where(ticket => ticket.IsCsi).ToList();
      var volumeNode = CurrentNode(volume);
      var wanted = WantedNode(csi, volume, pods, failedAttachPods);

      if (string.IsNullOrWhiteSpace(wanted))
        continue;

      var holding = nonCsi
        .Select(ticket => ticket.NodeId)
        .FirstOrDefault(node => !string.IsNullOrWhiteSpace(node)
          && !node.Equals(wanted, StringComparison.Ordinal));

      if (string.IsNullOrWhiteSpace(holding)) {
        if (string.IsNullOrWhiteSpace(volumeNode)
            || volumeNode.Equals(wanted, StringComparison.Ordinal))
          continue;

        holding = volumeNode;
      }

      var ticketLabel = string.Join(
        ", ",
        nonCsi.Select(ticket => string.IsNullOrWhiteSpace(ticket.Id) ? ticket.Type : ticket.Id));
      JsonPath.TryTimestamp(volume["metadata"]?["creationTimestamp"], out var created);
      var createdAt = created == default ? now : created;
      issues.Add(new ClusterIssue(
        $"longhorn/{JsonPath.Uid(volume)}/attach-conflict",
        "Volume "
          + name
          + " is held on "
          + holding
          + " by a "
          + ticketLabel
          + " ticket while CSI/pod needs "
          + wanted
          + ". Clear the UI/API ticket (Release for CSI) so Kubernetes can attach. Do not leave manual Attach on workload volumes.",
        name,
        "Volume",
        JsonPath.Age(createdAt, now),
        createdAt,
        "Error",
        ClusterIssues.Active));
    }

    return issues;
  }

  public static IReadOnlyList<AttachmentTicket> ParseTickets(JsonObject? attachment) {
    if (attachment?["spec"]?["attachmentTickets"] is not JsonObject tickets)
      return [];

    var statuses = attachment["status"]?["attachmentTicketStatuses"] as JsonObject;
    var list = new List<AttachmentTicket>();

    foreach (var pair in tickets) {
      if (pair.Value is not JsonObject body)
        continue;

      var id = Text(body["id"]);

      if (string.IsNullOrWhiteSpace(id))
        id = pair.Key;

      var type = Text(body["type"]);
      var nodeId = Text(body["nodeID"]);
      var satisfied = false;

      if (statuses is not null
          && (statuses[pair.Key] ?? statuses[id]) is JsonObject status) {
        satisfied = Text(status["satisfied"]).Equals("true", StringComparison.OrdinalIgnoreCase)
          || (status["satisfied"] is JsonValue flag && flag.TryGetValue<bool>(out var yes) && yes);
      }

      list.Add(new AttachmentTicket(id, type, nodeId, satisfied, IsCsiTicket(id, type)));
    }

    return list;
  }

  public static IReadOnlyList<string> NonCsiTicketIds(JsonObject? attachment) =>
    ParseTickets(attachment)
      .Where(ticket => !ticket.IsCsi)
      .Select(ticket => ticket.Id)
      .Where(id => !string.IsNullOrWhiteSpace(id))
      .Distinct(StringComparer.Ordinal)
      .ToList();

  public static bool HasCsiTicket(JsonObject? attachment) =>
    ParseTickets(attachment).Any(ticket => ticket.IsCsi);

  public static bool HasNonCsiTicket(JsonObject? attachment) =>
    ParseTickets(attachment).Any(ticket => !ticket.IsCsi);

  public static bool IsCsiTicket(string id, string type) {
    if (type.Equals(CsiAttacherType, StringComparison.OrdinalIgnoreCase))
      return true;

    return id.StartsWith("csi-", StringComparison.OrdinalIgnoreCase)
      || id.StartsWith("csi-attacher", StringComparison.OrdinalIgnoreCase);
  }

  public static string TicketTip(JsonObject? attachment) {
    var tickets = ParseTickets(attachment);

    if (tickets.Count == 0)
      return "";

    var lines = new List<string> { "Attachment tickets:" };

    foreach (var ticket in tickets) {
      var state = ticket.Satisfied ? "satisfied" : "pending";
      var id = string.IsNullOrWhiteSpace(ticket.Id) ? "(ticket)" : ticket.Id;
      var type = string.IsNullOrWhiteSpace(ticket.Type) ? "?" : ticket.Type;
      var node = string.IsNullOrWhiteSpace(ticket.NodeId) ? "(no node)" : ticket.NodeId;
      lines.Add(id + " (" + type + ") -> " + node + " [" + state + "]");
    }

    return string.Join('\n', lines);
  }

  public static string? AttachWorkloadWarning(JsonObject volume, JsonObject? attachment) {
    var hasCsi = HasCsiTicket(attachment);
    var boundWorkload = BoundWithWorkload(volume);

    if (!hasCsi && !boundWorkload)
      return null;

    return "Manual Attach adds a longhorn-ui ticket. On RWO workload volumes this can block CSI after a node move. Prefer CSI; use Attach only for maintenance / leftover recovery.";
  }

  private static bool BoundWithWorkload(JsonObject volume) {
    var status = volume["status"]?["kubernetesStatus"] as JsonObject;

    if (status is null)
      return false;

    var pvc = Text(status["pvcName"]);
    var ns = Text(status["namespace"]);

    if (string.IsNullOrWhiteSpace(pvc) || string.IsNullOrWhiteSpace(ns))
      return false;

    if (!string.IsNullOrWhiteSpace(Text(status["lastPVCRefAt"])))
      return false;

    var workloads = status["workloadsStatus"] as JsonArray;

    return workloads is { Count: > 0 };
  }

  private static string CurrentNode(JsonObject volume) {
    var node = Text(volume["status"]?["currentNodeID"]);

    if (string.IsNullOrWhiteSpace(node))
      node = Text(volume["spec"]?["nodeID"]);

    return node;
  }

  private static string WantedNode(
    IReadOnlyList<AttachmentTicket> csi,
    JsonObject volume,
    IEnumerable<JsonObject> pods,
    HashSet<string> failedAttachPods) {
    foreach (var ticket in csi) {
      if (!string.IsNullOrWhiteSpace(ticket.NodeId))
        return ticket.NodeId;
    }

    var status = volume["status"]?["kubernetesStatus"] as JsonObject;
    var pvc = Text(status?["pvcName"]);
    var ns = Text(status?["namespace"]);

    if (string.IsNullOrWhiteSpace(pvc) || string.IsNullOrWhiteSpace(ns))
      return "";

    foreach (var pod in pods) {
      if (!PodUsesClaim(pod, ns, pvc))
        continue;

      if (!PodNeedsVolume(pod, failedAttachPods))
        continue;

      var node = Text(pod["spec"]?["nodeName"]);

      if (!string.IsNullOrWhiteSpace(node))
        return node;
    }

    return "";
  }

  private static bool PodUsesClaim(JsonObject pod, string claimNamespace, string claimName) {
    if (!claimNamespace.Equals(JsonPath.Namespace(pod) ?? "", StringComparison.Ordinal))
      return false;

    var volumes = pod["spec"]?["volumes"] as JsonArray;

    if (volumes is null)
      return false;

    foreach (var volume in volumes.OfType<JsonObject>()) {
      var claim = Text(volume["persistentVolumeClaim"]?["claimName"]);

      if (claim.Equals(claimName, StringComparison.Ordinal))
        return true;
    }

    return false;
  }

  private static bool PodNeedsVolume(JsonObject pod, HashSet<string> failedAttachPods) {
    var key = (JsonPath.Namespace(pod) ?? "") + "/" + JsonPath.Name(pod);

    if (failedAttachPods.Contains(key))
      return true;

    var phase = Text(pod["status"]?["phase"]);

    if (!phase.Equals("Running", StringComparison.OrdinalIgnoreCase)
        && !phase.Equals("Succeeded", StringComparison.OrdinalIgnoreCase))
      return true;

    var conditions = pod["status"]?["conditions"] as JsonArray;
    var ready = conditions?.OfType<JsonObject>()
      .FirstOrDefault(condition => Text(condition["type"]) == "Ready");

    return ready is not null
      && !Text(ready["status"]).Equals("True", StringComparison.OrdinalIgnoreCase);
  }

  private static HashSet<string> FailedAttachPods(IEnumerable<JsonObject>? events) {
    var keys = new HashSet<string>(StringComparer.Ordinal);

    if (events is null)
      return keys;

    foreach (var ev in events) {
      var reason = Text(ev["reason"]);

      if (!reason.Equals("FailedAttachVolume", StringComparison.OrdinalIgnoreCase)
          && !reason.Equals("FailedMount", StringComparison.OrdinalIgnoreCase))
        continue;

      var involved = ev["involvedObject"] as JsonObject;

      if (!Text(involved?["kind"]).Equals("Pod", StringComparison.OrdinalIgnoreCase))
        continue;

      var name = Text(involved?["name"]);
      var ns = Text(involved?["namespace"]);

      if (!string.IsNullOrWhiteSpace(name))
        keys.Add(ns + "/" + name);
    }

    return keys;
  }

  private static string Text(JsonNode? node) =>
    JsonPath.Text(node);

  public sealed record AttachmentTicket(
    string Id,
    string Type,
    string NodeId,
    bool Satisfied,
    bool IsCsi);
}
