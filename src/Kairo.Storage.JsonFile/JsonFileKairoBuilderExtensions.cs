using Kairo.Storage.JsonFile;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo;

/// <summary>Registers the JSON file storage.</summary>
public static class JsonFileKairoBuilderExtensions
{
    /// <summary>
    /// Stores jobs in a JSON file at <paramref name="path"/>, durable across restarts, for one process. The
    /// storage opens the files when it is first resolved, and fails if another process uses them.
    /// </summary>
    public static KairoBuilder UseJsonFileStorage(
        this KairoBuilder builder,
        string path,
        Action<JsonFileStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        JsonFileStorageOptions options = new JsonFileStorageOptions { Path = path };
        if (configure is not null)
        {
            configure(options);
        }

        // Fails here, at startup, when the options are wrong.
        options.Validate();

        builder.Services.AddSingleton(services => new JsonFileJobStorage(options));
        builder.UseStorage(services => services.GetRequiredService<JsonFileJobStorage>());
        return builder;
    }
}
