namespace MaksIT.ClusterConsole.Client.Ollama;

/// <summary>MaksIT Ollama Proxy request headers (see maksit-ollama-proxy docs/clients.md).</summary>
public static class OllamaProxyHeaders {
  /// <summary>Workload affinity for inference/pull. Required by the proxy on /api/chat and /api/generate.</summary>
  public const string Group = "X-MaksIT-Proxy-Group";
}
