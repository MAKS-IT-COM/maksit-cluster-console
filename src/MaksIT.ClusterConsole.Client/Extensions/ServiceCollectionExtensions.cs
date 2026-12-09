using Microsoft.Extensions.DependencyInjection;
using MaksIT.ClusterConsole.Client.Ollama;


namespace MaksIT.ClusterConsole.Client.Extensions;

/// <summary>
/// Registers the Ollama chat client used by the cluster assistant (local Ollama or MaksIT Ollama Proxy).
/// </summary>
public static class ServiceCollectionExtensions {
  /// <summary>
  /// Adds <see cref="IOllamaChatClient"/> as a typed <see cref="HttpClient"/>.
  /// </summary>
  public static IServiceCollection AddOllamaChatClient(this IServiceCollection services) {
    services.AddHttpClient<IOllamaChatClient, OllamaChatClient>(client => {
      client.Timeout = Timeout.InfiniteTimeSpan;
    });

    return services;
  }
}
