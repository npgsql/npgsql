using NUnit.Framework;
using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using static Npgsql.Tests.TestUtil;

namespace Npgsql.Tests;

public class NotificationTests : TestBase
{
    [Test, Description("Simple LISTEN/NOTIFY scenario")]
    public void Notification()
    {
        var notify = GetUniqueIdentifier(nameof(NotificationTests));

        using var conn = OpenConnection();
        var receivedNotification = false;
        conn.ExecuteNonQuery($"LISTEN {notify}");
        conn.Notification += (o, e) => receivedNotification = true;
        conn.ExecuteNonQuery($"NOTIFY {notify}");
        Assert.That(receivedNotification);
    }

    [Test, Description("Generates a notification that arrives after reader data that is already being read")]
    [IssueLink("https://github.com/npgsql/npgsql/issues/252")]
    public async Task Notification_after_data()
    {
        var notify = GetUniqueIdentifier(nameof(NotificationTests));

        var receivedNotification = false;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"LISTEN {notify}";
        cmd.ExecuteNonQuery();
        conn.Notification += (o, e) => receivedNotification = true;

        cmd.CommandText = "SELECT generate_series(1,10000)";
        using (var reader = cmd.ExecuteReader())
        {
            //After "notify notifytest1", a notification message will be sent to client,
            //And so the notification message will stick with the last response message of "select generate_series(1,10000)" in Npgsql's tcp receiving buffer.
            using (var conn2 = new NpgsqlConnection(ConnectionString))
            {
                conn2.Open();
                using (var command = conn2.CreateCommand())
                {
                    command.CommandText = $"NOTIFY {notify}";
                    command.ExecuteNonQuery();
                }
            }

            // Allow some time for the notification to get delivered
            await Task.Delay(2000);

            Assert.That(reader.Read());
            Assert.That(reader.GetValue(0), Is.EqualTo(1));
        }

        Assert.That(conn.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
        Assert.That(receivedNotification);
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/1024")]
    public void Wait()
    {
        var notify = GetUniqueIdentifier(nameof(NotificationTests));

        using var conn = OpenConnection();
        using var notifyingConn = OpenConnection();
        var receivedNotification = false;
        conn.ExecuteNonQuery($"LISTEN {notify}");
        notifyingConn.ExecuteNonQuery($"NOTIFY {notify}");
        conn.Notification += (o, e) => receivedNotification = true;
        Assert.That(conn.Wait(0), Is.EqualTo(true));
        Assert.That(receivedNotification);
        Assert.That(conn.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/1024")]
    public void Wait_with_timeout()
    {
        using var conn = OpenConnection();
        Assert.That(conn.Wait(100), Is.EqualTo(false));
        Assert.That(conn.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
    }

    [Test]
    public void Wait_with_prepended_message()
    {
        using var dataSource = CreateDataSource();
        using (dataSource.OpenConnection()) {}  // A DISCARD ALL is now prepended in the connection's write buffer
        using var conn = dataSource.OpenConnection();
        Assert.That(conn.Wait(100), Is.EqualTo(false));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/1024")]
    public async Task WaitAsync()
    {
        var notify = GetUniqueIdentifier(nameof(NotificationTests));

        await using var conn = await OpenConnectionAsync();
        await using var notifyingConn = await OpenConnectionAsync();
        var receivedNotification = false;
        await conn.ExecuteNonQueryAsync($"LISTEN {notify}");
        await notifyingConn.ExecuteNonQueryAsync($"NOTIFY {notify}");
        conn.Notification += (o, e) => receivedNotification = true;
        await conn.WaitAsync(0);
        Assert.That(receivedNotification);
        Assert.That(await conn.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1));
    }

    [Test]
    public void WaitAsync_with_timeout()
    {
        using var conn = OpenConnection();
        Assert.That(async () => await conn.WaitAsync(100), Is.EqualTo(false));
        Assert.That(conn.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
    }

    [Test]
    public void Wait_with_keepalive()
    {
        var notify = GetUniqueIdentifier(nameof(NotificationTests));

        using var dataSource = CreateDataSource(csb =>
        {
            csb.KeepAlive = 1;
            csb.Pooling = false;
        });
        using var conn = dataSource.OpenConnection();
        using var notifyingConn = dataSource.OpenConnection();
        conn.ExecuteNonQuery($"LISTEN {notify}");
        var notificationTask = Task.Delay(2000).ContinueWith(t => notifyingConn.ExecuteNonQuery($"NOTIFY {notify}"));
        conn.Wait();
        Assert.That(conn.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
        // A safeguard against closing an active connection
        notificationTask.GetAwaiter().GetResult();
        //Assert.That(TestLoggerSink.Records, Has.Some.With.Property("EventId").EqualTo(new EventId(NpgsqlEventId.Keepalive)));
    }

    [Test]
    public async Task WaitAsync_with_keepalive()
    {
        var notify = GetUniqueIdentifier(nameof(NotificationTests));

        await using var dataSource = CreateDataSource(csb =>
        {
            csb.KeepAlive = 1;
            csb.Pooling = false;
        });
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var notifyingConn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteNonQueryAsync($"LISTEN {notify}");
        var notificationTask = Task.Delay(2000).ContinueWith(t => notifyingConn.ExecuteNonQuery($"NOTIFY {notify}"));
        await conn.WaitAsync();
        //Assert.That(TestLoggerSink.Records, Has.Some.With.Property("EventId").EqualTo(new EventId(NpgsqlEventId.Keepalive)));
        Assert.That(await conn.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1));
        // A safeguard against closing an active connection
        await notificationTask;
    }

    [Test]
    public async Task WaitAsync_cancellation()
    {
        var notify = GetUniqueIdentifier(nameof(NotificationTests));

        using (var conn = OpenConnection())
        {
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await conn.WaitAsync(new CancellationToken(true)));
            Assert.That(conn.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
        }

        using (var conn = OpenConnection())
        {
            conn.ExecuteNonQuery($"LISTEN {notify}");
            var cts = new CancellationTokenSource(1000);
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await conn.WaitAsync(cts.Token));
            Assert.That(conn.ExecuteScalar("SELECT 1"), Is.EqualTo(1));
        }
    }

    [Test]
    public void Wait_breaks_connection()
    {
        using var dataSource = CreateDataSource();
        using var conn = dataSource.OpenConnection();
        Task.Delay(1000).ContinueWith(t =>
        {
            using var conn2 = OpenConnection();
            conn2.ExecuteNonQuery($"SELECT pg_terminate_backend({conn.ProcessID})");
        });

        var pgEx = Assert.Throws<PostgresException>(conn.Wait)!;
        Assert.That(pgEx.SqlState, Is.EqualTo(PostgresErrorCodes.AdminShutdown));
        Assert.That(conn.FullState, Is.EqualTo(ConnectionState.Broken));
    }

    [Test]
    public async Task WaitAsync_breaks_connection()
    {
        using var dataSource = CreateDataSource();
        using var conn = dataSource.OpenConnection();
        _ = Task.Delay(1000).ContinueWith(t =>
        {
            using var conn2 = OpenConnection();
            conn2.ExecuteNonQuery($"SELECT pg_terminate_backend({conn.ProcessID})");
        });

        var pgEx = (await Assert.ThrowsAsync<PostgresException>(async () => await conn.WaitAsync()))!;
        Assert.That(pgEx.SqlState, Is.EqualTo(PostgresErrorCodes.AdminShutdown));
        Assert.That(conn.FullState, Is.EqualTo(ConnectionState.Broken));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/4911")]
    public async Task Big_notice_while_loading_types()
    {
        await using var adminConn = await OpenConnectionAsync();
        // Max notification payload is 8000
        await using var dataSource = CreateDataSource(csb => csb.ReadBufferSize = 4096);
        await using var conn = await dataSource.OpenConnectionAsync();

        var notify = GetUniqueIdentifier(nameof(Big_notice_while_loading_types));
        await conn.ExecuteNonQueryAsync($"LISTEN {notify}");
        var payload = new string('a', 5000);
        await adminConn.ExecuteNonQueryAsync($"NOTIFY {notify}, '{payload}'");

        await conn.ReloadTypesAsync();
    }

    [Test]
    public async Task Wait_with_keepalive_returns_false_when_timeout_expires_during_keepalive([Values] bool async)
    {
        await using var postmaster = Support.PgPostmasterMock.Start(ConnectionString);
        await using var dataSource = CreateDataSource(
            new NpgsqlConnectionStringBuilder(postmaster.ConnectionString) { KeepAlive = 1 }.ToString());
        await using var conn = await dataSource.OpenConnectionAsync();
        var server = await postmaster.WaitForServerConnection();

        var waitTask = async
            ? conn.WaitAsync(1200)
            : Task.Run(() => conn.Wait(1200));

        try
        {
            await server.ExpectMessage(FrontendMessageCode.Sync).WaitAsync(TimeSpan.FromSeconds(5));
            // Delay so total elapsed (~1400ms) exceeds the 1200ms Wait timeout.
            await Task.Delay(400);
            await server.WriteReadyForQuery().FlushAsync();

            var received = await waitTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.That(received, Is.False);
        }
        finally
        {
            if (!waitTask.IsCompleted)
                server.Close();
        }
    }

    [Test]
    public async Task Wait_with_keepalive_breaks_connection_on_unexpected_message([Values] bool async)
    {
        await using var postmaster = Support.PgPostmasterMock.Start(ConnectionString);
        await using var dataSource = CreateDataSource(
            new NpgsqlConnectionStringBuilder(postmaster.ConnectionString) { KeepAlive = 1 }.ToString());
        await using var conn = await dataSource.OpenConnectionAsync();
        var server = await postmaster.WaitForServerConnection();

        var waitTask = async
            ? conn.WaitAsync(3000)
            : Task.Run(() => conn.Wait(3000));

        await server.ExpectMessage(FrontendMessageCode.Sync).WaitAsync(TimeSpan.FromSeconds(5));
        await server.WriteCommandComplete().WriteReadyForQuery().FlushAsync();

        var ex = (await Assert.ThrowsAsync<NpgsqlException>(async () => await waitTask.WaitAsync(TimeSpan.FromSeconds(5))))!;
        Assert.That(ex.Message, Does.Contain(nameof(BackendMessageCode.ReadyForQuery)));
        Assert.That(conn.FullState, Is.EqualTo(ConnectionState.Broken));
    }
}
