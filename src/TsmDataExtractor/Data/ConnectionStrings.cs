using System.Globalization;
using Npgsql;

namespace TsmDataExtractor.Data;

public static class ConnectionStrings
{
    /// <summary>Reads simple KEY=value entries from the nearest local .env.local file.</summary>
    public static IReadOnlyDictionary<string, string> ReadLocalEnvironment()
    {
        var directories = new[] { Environment.CurrentDirectory, AppContext.BaseDirectory };
        foreach (var start in directories)
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var path = Path.Combine(directory.FullName, ".env.local");
                if (!File.Exists(path))
                {
                    continue;
                }

                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var originalLine in File.ReadLines(path))
                {
                    var line = originalLine.Trim().TrimStart('\uFEFF');
                    if (line.Length == 0 || line.StartsWith('#'))
                    {
                        continue;
                    }

                    var separator = line.IndexOf('=');
                    if (separator <= 0)
                    {
                        continue;
                    }

                    var key = line[..separator].Trim();
                    var value = line[(separator + 1)..].Trim();
                    if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'')
                    {
                        value = value[1..^1];
                    }

                    values[key] = value;
                }

                return values;
            }
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>Accepts an Npgsql connection string or a postgres:// / postgresql:// URL (as issued by Neon).</summary>
    public static string Normalize(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("postgres" or "postgresql"))
        {
            var settings = new NpgsqlConnectionStringBuilder(value);
            if (!settings.ShouldSerialize("Timeout"))
            {
                settings.Timeout = 60;
            }

            return settings.ConnectionString;
        }

        var credentials = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort ? 5432 : uri.Port,
            Username = Uri.UnescapeDataString(credentials[0]),
            Password = credentials.Length == 2 ? Uri.UnescapeDataString(credentials[1]) : null,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Timeout = 60,
        };

        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0]);
            var val = pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
            switch (key.ToLowerInvariant())
            {
                case "sslmode":
                    builder.SslMode = Enum.Parse<SslMode>(val.Replace("-", ""), ignoreCase: true);
                    break;
                case "channel_binding":
                    builder.ChannelBinding = Enum.Parse<ChannelBinding>(val, ignoreCase: true);
                    break;
                case "connect_timeout":
                    builder.Timeout = int.Parse(val, CultureInfo.InvariantCulture);
                    break;
            }
        }

        return builder.ConnectionString;
    }
}
