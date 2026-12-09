using Maiordomus.Application.Common.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Transcription;

public static class ServiceExtensions
{
    /// <summary>
    /// Registers the speech transcriber: the HTTP client of the local service when <c>TRANSCRIPTION_URL</c> is set, else
    /// a disabled one (voice notes are then answered with a short "not set up" message). With the URL, the
    /// <see cref="TranscriptionProbe"/> logs when the service goes down or comes back.
    /// </summary>
    public static IServiceCollection AddMaiordomusTranscription(this IServiceCollection services, IConfiguration configuration)
    {
        var options = TranscriptionOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        if (!options.IsConfigured)
        {
            services.AddSingleton<ISpeechTranscriber, DisabledSpeechTranscriber>();
            return services;
        }

        services.AddSingleton(sp => new HttpSpeechTranscriber(
            TranscriptionHttp.CreateClient(), options, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<HttpSpeechTranscriber>>()));
        services.AddSingleton<ISpeechTranscriber>(sp => sp.GetRequiredService<HttpSpeechTranscriber>());
        services.AddSingleton<TranscriptionProbe>();
        services.AddHostedService(sp => sp.GetRequiredService<TranscriptionProbe>());
        return services;
    }
}
