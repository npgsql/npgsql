using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using DotNet.Testcontainers.Configurations;
using Testcontainers.PostgreSql;

namespace Npgsql.Tests.Support;

static class PostgreSqlContainerExtensions
{
    public static async Task EnableSslAsync(this PostgreSqlContainer container)
    {
        const UnixFileModes certMode = UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.GroupRead | UnixFileModes.OtherRead;
        const UnixFileModes keyMode = UnixFileModes.UserRead | UnixFileModes.UserWrite;
        const string sslCertPath = "/var/lib/postgresql/server.crt";
        const string sslKeyPath = "/var/lib/postgresql/server.key";
        const string configureSsl = $"""
                                     ALTER SYSTEM SET ssl = 'on';
                                     ALTER SYSTEM SET ssl_cert_file = '{sslCertPath}';
                                     ALTER SYSTEM SET ssl_key_file = '{sslKeyPath}';
                                     """;

        var uid = uint.Parse((await container.ExecAsync(["id", "-u", "postgres"])).Stdout);
        var gid = uint.Parse((await container.ExecAsync(["id", "-g", "postgres"])).Stdout);

        await container.CopyAsync(GetBuildFileContents("server.crt"), sslCertPath, uid, gid, certMode);
        await container.CopyAsync(GetBuildFileContents("server.key"), sslKeyPath, uid, gid, keyMode);

        await container.ExecScriptAsync(configureSsl);

        await container.StopAsync();
        await container.StartAsync();
    }

    static byte[] GetBuildFileContents(string file, [CallerFilePath] string path = "")
        => File.ReadAllBytes(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "..", ".build", file)));
}
