using NpgsqlTypes;
using NUnit.Framework;
using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Npgsql.Tests.TestUtil;

namespace Npgsql.Tests;

public class AutoPrepareTests : TestBase
{
    [Test]
    public void Basic()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn = dataSource.OpenConnection();
        using var checkCmd = new NpgsqlCommand(CountPreparedStatements, conn);
        checkCmd.Prepare();

        conn.ExecuteNonQuery("SELECT 1");
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(0));

        using (var cmd = new NpgsqlCommand("SELECT 1", conn))
        {
            Assert.That(cmd.IsPrepared, Is.False);
            cmd.ExecuteScalar();
            Assert.That(cmd.IsPrepared, Is.True);
            Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
            cmd.ExecuteScalar();
            Assert.That(cmd.IsPrepared, Is.True);
            Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
        }

        using (var cmd = new NpgsqlCommand("SELECT 1", conn))
        {
            cmd.ExecuteScalar();
            Assert.That(cmd.IsPrepared, Is.True);
        }
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
    }

    [Test, Description("Passes the maximum limit for autoprepared statements, recycling the least-recently used one")]
    public void Recycle()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.AutoPrepareMinUsages = 2;
            csb.MaxAutoPrepare = 2;
        });
        using var conn = dataSource.OpenConnection();
        using var checkCmd = new NpgsqlCommand(CountPreparedStatements, conn);
        checkCmd.Prepare();

        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(0));
        var cmd1 = new NpgsqlCommand("SELECT 1", conn);
        cmd1.ExecuteNonQuery(); cmd1.ExecuteNonQuery();
        Assert.That(cmd1.IsPrepared, Is.True);
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));

        var cmd2 = new NpgsqlCommand("SELECT 2", conn);
        cmd2.ExecuteNonQuery(); cmd2.ExecuteNonQuery();
        Assert.That(cmd2.IsPrepared, Is.True);
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(2));

        cmd1.ExecuteNonQuery();

        // Cause another statement to be autoprepared. This should eject cmd2.
        conn.ExecuteNonQuery("SELECT 3"); conn.ExecuteNonQuery("SELECT 3");
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(2));

        cmd2.ExecuteNonQuery();
        Assert.That(cmd2.IsPrepared, Is.False);
        using (var getTextCmd = new NpgsqlCommand("SELECT statement FROM pg_prepared_statements WHERE statement NOT LIKE '%COUNT%' ORDER BY statement", conn))
        using (var reader = getTextCmd.ExecuteReader())
        {
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("SELECT 1"));
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("SELECT 3"));
        }
    }

    [Test]
    public void Persist()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });

        using (var conn = dataSource.OpenConnection())
        using (var checkCmd = new NpgsqlCommand(CountPreparedStatements, conn))
        {
            checkCmd.Prepare();
            conn.ExecuteNonQuery("SELECT 1"); conn.ExecuteNonQuery("SELECT 1");
            Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
        }

        // We now have two prepared statements which should be persisted

        using (var conn = dataSource.OpenConnection())
        using (var checkCmd = new NpgsqlCommand(CountPreparedStatements, conn))
        {
            checkCmd.Prepare();
            Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
            using (var cmd = new NpgsqlCommand("SELECT 1", conn))
            {
                cmd.ExecuteScalar();
                //Assert.That(cmd.IsPrepared);
            }
            Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Positional_parameter()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.AutoPrepareMinUsages = 2;
            csb.MaxAutoPrepare = 2;
        });
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var checkCmd = new NpgsqlCommand(CountPreparedStatements, conn);
        await checkCmd.PrepareAsync();

        await using var cmd = new NpgsqlCommand("SELECT $1", conn);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = 8 });

        Assert.That(cmd.IsPrepared, Is.False);
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(8));
        Assert.That(cmd.IsPrepared, Is.False);
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(8));
        Assert.That(cmd.IsPrepared, Is.True);
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(8));
        Assert.That(cmd.IsPrepared, Is.True);
    }

    [Test]
    public void Promote_auto_to_explicit()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn = dataSource.OpenConnection();
        using var checkCmd = new NpgsqlCommand(CountPreparedStatements, conn);
        using var cmd1 = new NpgsqlCommand("SELECT 1", conn);
        using var cmd2 = new NpgsqlCommand("SELECT 1", conn);
        checkCmd.Prepare();

        cmd1.ExecuteNonQuery(); cmd1.ExecuteNonQuery();
        // cmd1 is now autoprepared
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
        Assert.That(conn.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(2));

        // Promote (replace) the autoprepared statement with an explicit one.
        cmd2.Prepare();
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
        Assert.That(conn.Connector.PreparedStatementManager.NumPrepared, Is.EqualTo(2));

        // cmd1's statement is no longer valid (has been closed), make sure it still works (will run unprepared)
        cmd2.ExecuteScalar();

        // Other commands with the same SQL should use the explicit statement rather than prepare another one
        using (var cmd4 = new NpgsqlCommand("SELECT 1", conn))
        {
            cmd4.ExecuteNonQuery(); cmd4.ExecuteNonQuery();
        }
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));

        // Trigger autoprepare on a different query to confirm we didn't leave replaced statement in a bad state
        using var cmd3 = new NpgsqlCommand("SELECT 2", conn);
        cmd3.ExecuteNonQuery(); cmd3.ExecuteNonQuery();
    }

    [Test]
    public void Candidate_eject()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 3;
        });
        using var conn = dataSource.OpenConnection();
        using var cmd = conn.CreateCommand();

        for (var i = 0; i < PreparedStatementManager.CandidateCount; i++)
        {
            cmd.CommandText = $"SELECT {i}";
            cmd.ExecuteNonQuery();
        }

        // The candidate list is now full with single-use statements.

        cmd.CommandText = "SELECT 'double_use'";
        cmd.ExecuteNonQuery(); cmd.ExecuteNonQuery();
        // We now have a single statement that has been used twice.

        for (var i = PreparedStatementManager.CandidateCount; i < PreparedStatementManager.CandidateCount * 2; i++)
        {
            cmd.CommandText = $"SELECT {i}";
            cmd.ExecuteNonQuery();
        }

        // The new single-use statements should have ejected all previous single-use statements
        cmd.CommandText = "SELECT 1";
        cmd.ExecuteNonQuery(); cmd.ExecuteNonQuery();
        Assert.That(cmd.IsPrepared, Is.False);

        // But the double-use statement should still be there
        cmd.CommandText = "SELECT 'double_use'";
        cmd.ExecuteNonQuery();
        Assert.That(cmd.IsPrepared, Is.True);
    }

    [Test]
    public void One_command_same_sql_twice()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn = dataSource.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT 1; SELECT 1; SELECT 1; SELECT 1", conn);
        //cmd.Prepare();
        //Assert.That(cmd.IsPrepared, Is.True);
        cmd.ExecuteNonQuery();
        Assert.That(conn.ExecuteScalar(CountPreparedStatements), Is.EqualTo(1));
    }

    [Test]
    public void Across_close_open_different_connector()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn1 = dataSource.CreateConnection();
        using var conn2 = dataSource.CreateConnection();
        using var cmd = new NpgsqlCommand("SELECT 1", conn1);
        conn1.Open();
        cmd.ExecuteNonQuery(); cmd.ExecuteNonQuery();
        Assert.That(cmd.IsPrepared, Is.True);
        var processId = conn1.ProcessID;
        conn1.Close();
        conn2.Open();
        conn1.Open();
        Assert.That(conn1.ProcessID, Is.Not.EqualTo(processId));
        Assert.That(cmd.IsPrepared, Is.False);
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(1));  // Execute unprepared
        cmd.Prepare();
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(1));
    }

    [Test]
    public void Unprepare_all()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn = dataSource.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT 1", conn);
        cmd.Prepare();  // Explicit
        conn.ExecuteNonQuery("SELECT 2"); conn.ExecuteNonQuery("SELECT 2");  // Auto
        Assert.That(conn.ExecuteScalar(CountPreparedStatements), Is.EqualTo(2));
        conn.UnprepareAll();
        Assert.That(conn.ExecuteScalar(CountPreparedStatements), Is.Zero);
    }

    [Test, Description("Prepares the same SQL with different parameters (overloading)")]
    public void Overloaded_sql()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn = dataSource.OpenConnection();
        using (var cmd = new NpgsqlCommand("SELECT @p", conn))
        {
            cmd.Parameters.AddWithValue("p", NpgsqlDbType.Integer, 8);
            cmd.ExecuteNonQuery();
            cmd.ExecuteNonQuery();
            Assert.That(cmd.IsPrepared, Is.True);
        }
        using (var cmd = new NpgsqlCommand("SELECT @p", conn))
        {
            cmd.Parameters.AddWithValue("p", NpgsqlDbType.Text, "foo");
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo("foo"));
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo("foo"));
            Assert.That(cmd.IsPrepared, Is.False);
        }

        // SQL overloading is a pretty rare/exotic scenario. Handling it properly would involve keying
        // prepared statements not just by SQL but also by the parameter types, which would pointlessly
        // increase allocations. Instead, the second execution simply runs unprepared.
        Assert.That(conn.ExecuteScalar(CountPreparedStatements), Is.EqualTo(1));
    }

    [Test, Description("Tests parameter derivation a parameterized query (CommandType.Text) that is already auto-prepared.")]
    public void Derive_parameters_for_auto_prepared_statement()
    {
        const string query = "SELECT @p::integer";
        const int answer = 42;
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn = dataSource.OpenConnection();
        using var checkCmd = new NpgsqlCommand(CountPreparedStatements, conn);
        using var cmd = new NpgsqlCommand(query, conn);
        checkCmd.Prepare();
        cmd.Parameters.AddWithValue("@p", NpgsqlDbType.Integer, answer);
        cmd.ExecuteNonQuery(); cmd.ExecuteNonQuery(); // cmd1 is now autoprepared
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(1));
        Assert.That(conn.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(2));

        // Derive parameters for the already autoprepared statement
        NpgsqlCommandBuilder.DeriveParameters(cmd);
        Assert.That(cmd.Parameters.Count, Is.EqualTo(1));
        Assert.That(cmd.Parameters[0].ParameterName, Is.EqualTo("p"));

        // DeriveParameters should have silently unprepared the autoprepared statements
        Assert.That(checkCmd.ExecuteScalar(), Is.EqualTo(0));
        Assert.That(conn.Connector.PreparedStatementManager.NumPrepared, Is.EqualTo(1));

        cmd.Parameters["@p"].Value = answer;
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(answer));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/2644")]
    public void Row_description_properly_cloned()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        using var conn = dataSource.OpenConnection();
        conn.UnprepareAll();
        using var cmd1 = new NpgsqlCommand("SELECT 1 AS foo", conn);
        using var cmd2 = new NpgsqlCommand("SELECT 1 AS bar", conn);

        cmd1.ExecuteNonQuery();
        cmd1.ExecuteNonQuery();  // Query is now auto-prepared
        cmd2.ExecuteNonQuery();
        using var reader = cmd1.ExecuteReader();
        Assert.That(reader.GetName(0), Is.EqualTo("foo"));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/3106")]
    public async Task Dont_auto_prepare_more_than_max_statements_in_batch()
    {
        const int maxAutoPrepare = 50;

        await using var dataSource = CreateDataSource(csb => csb.MaxAutoPrepare = maxAutoPrepare);
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var i = 0; i < 100; i++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = string.Join("", Enumerable.Range(0, 100).Select(n => $"SELECT {n};"));
            await command.ExecuteNonQueryAsync();
        }

        Assert.That(await connection.ExecuteScalarAsync(CountPreparedStatements), Is.LessThanOrEqualTo(maxAutoPrepare));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/3106")]
    public async Task Dont_auto_prepare_more_than_max_statements_in_batch_random()
    {
        const int maxAutoPrepare = 10;

        await using var dataSource = CreateDataSource(csb => csb.MaxAutoPrepare = maxAutoPrepare);
        await using var connection = await dataSource.OpenConnectionAsync();
        var random = new Random(1);
        for (var i = 0; i < 100; i++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = string.Join("", Enumerable.Range(0, 100).Select(n => $"SELECT {random.Next(200)};"));
            await command.ExecuteNonQueryAsync();
        }

        Assert.That(await connection.ExecuteScalarAsync(CountPreparedStatements), Is.LessThanOrEqualTo(maxAutoPrepare));
    }

    [Test]
    public async Task Replace_and_execute_within_same_batch()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 1;
            csb.AutoPrepareMinUsages = 2;
        });
        await using var connection = await dataSource.OpenConnectionAsync();
        for (var i = 0; i < 2; i++)
            await connection.ExecuteNonQueryAsync("SELECT 1");

        // SELECT 1 is now auto-prepared and occupying the only slot.
        // Within the same batch, cause another SQL to replace it, and then execute it.
        await connection.ExecuteNonQueryAsync("SELECT 2; SELECT 2; SELECT 1");
    }

    // Exclude some internal Npgsql queries which include pg_type as well as the count statement itself
    const string CountPreparedStatements = """
SELECT COUNT(*) FROM pg_prepared_statements
WHERE statement NOT LIKE '%pg_prepared_statements%'
AND statement NOT LIKE '%pg_type%'
""";

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/2665")]
    public async Task Auto_prepared_command_failure()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        await using var conn = await dataSource.OpenConnectionAsync();

        var tableName = await GetTempTableName(conn);
        await conn.ExecuteNonQueryAsync($"CREATE TABLE {tableName} (id integer)");

        await using (var command = new NpgsqlCommand($"INSERT INTO {tableName} (id) VALUES (1)", conn))
        {
            await command.ExecuteNonQueryAsync();
            await conn.ExecuteNonQueryAsync($"DROP TABLE {tableName}");
            await Assert.ThrowsAsync<PostgresException>(async () => await command.ExecuteNonQueryAsync());
        }

        await conn.ExecuteNonQueryAsync($"CREATE TABLE {tableName} (id integer)");

        await using (var command = new NpgsqlCommand($"INSERT INTO {tableName} (id) VALUES (1)", conn))
        {
            await command.ExecuteNonQueryAsync();
            await command.ExecuteNonQueryAsync();
        }
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/3002")]
    public void Replace_with_bad_sql()
    {
        using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 2;
            csb.AutoPrepareMinUsages = 1;
        });
        using var conn = dataSource.OpenConnection();

        conn.ExecuteNonQuery("SELECT 1");
        conn.ExecuteNonQuery("SELECT 2");

        // Attempt to replace SELECT 1, but fail because of bad SQL.
        // Because of the issue, PreparedStatementManager.NumPrepared is reduced from 2 to 1
        Assert.That(() => conn.ExecuteNonQuery("SELECTBAD"), Throws.Exception.TypeOf<PostgresException>()
            .With.Property(nameof(PostgresException.SqlState)).EqualTo(PostgresErrorCodes.SyntaxError));
        // Prevent SELECT 2 from being the LRU
        conn.ExecuteNonQuery("SELECT 2");
        // And attempt to replace again, reducing PreparedStatementManager.NumPrepared to 0
        Assert.That(() => conn.ExecuteNonQuery("SELECTBAD"), Throws.Exception.TypeOf<PostgresException>()
            .With.Property(nameof(PostgresException.SqlState)).EqualTo(PostgresErrorCodes.SyntaxError));

        // Since PreparedStatementManager.NumPrepared is 0, Npgsql will now send DISCARD ALL, but our internal state thinks
        // SELECT 2 is still prepared.
        conn.Close();
        conn.Open();

        Assert.That(conn.ExecuteScalar("SELECT 2"), Is.EqualTo(2));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/4082")]
    public async Task Batch_statement_execution_error_cleanup()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 2;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var conn = await dataSource.OpenConnectionAsync();
        var funcName = await GetTempFunctionName(conn);

        // Create a function we can use to raise an error with a single statement
        await conn.ExecuteNonQueryAsync(
$"""
CREATE OR REPLACE FUNCTION {funcName}() RETURNS VOID AS
    'BEGIN RAISE EXCEPTION ''testexception'' USING ERRCODE = ''12345'', DETAIL = ''testdetail''; END;'
LANGUAGE 'plpgsql';
""");

        conn.UnprepareAll();

        // Occupy _auto1 and _auto2
        await conn.ExecuteNonQueryAsync("SELECT 1");
        await conn.ExecuteNonQueryAsync("SELECT 2");

        // Execute two new SELECTs which will replace the above two. _auto1 will now contain SELECT pg_temp.emit_exception()
        // and _auto2 will contain SELECT 4. Note that they must be in this order because only the statements following
        // the error-triggering statement will be unprepared.
        //
        // We expect error 12345. Prior to the error being raised, the SELECT pg_temp.emit_exception will be successfully prepared
        // and the previous _auto1 (SELECT 1) will be successfully closed. However, the subsequent SELECT 4 will not be prepared,
        // and the previous _auto2 (SELECT 2) will not be properly closed. SELECT 4 will then be unprepared.
        var ex = (await Assert.ThrowsAsync<PostgresException>(async () => await conn.ExecuteNonQueryAsync($"SELECT {funcName}(); SELECT 4")))!;
        Assert.That(ex, Is.TypeOf<PostgresException>().With.Property(nameof(PostgresException.SqlState)).EqualTo("12345"));

        // The PreparedStatementManager prioritises replacement of unprepared statements, so we know this will replace SELECT 4 in
        // _auto2. The code previously assumed that cleanup was never required when replacing an unprepared statement (since it
        // was never prepared in PG) and this is true in most cases. However, in this case, SELECT 3 needs to logically replace
        // SELECT 2.
        //
        // Due to the bug, _auto2 never gets cleaned up and this throws a 42P05 (prepared statement "_auto2" already exists)
        // when we try to use that slot
        Assert.That(await conn.ExecuteScalarAsync("SELECT 3"), Is.EqualTo(3));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/4404"), IssueLink("https://github.com/npgsql/npgsql/issues/5220")]
    public async Task SchemaOnly()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.AutoPrepareMinUsages = 2;
            csb.MaxAutoPrepare = 10;
        });
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);

        for (var i = 0; i < 5; i++)
        {
            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly);
        }

        // Make sure there is no protocol desync due to #5220
        await cmd.ExecuteScalarAsync();
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6038")]
    public async Task Auto_prepared_schema_only_correct_schema()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 1;
            csb.AutoPrepareMinUsages = 5;
        });
        await using var connection = await dataSource.OpenConnectionAsync();
        var table1 = await CreateTempTable(connection, "foo int");
        var table2 = await CreateTempTable(connection, "bar int");

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {table1}";
        for (var i = 0; i < 5; i++)
        {
            // Make sure we prepare the first query
            await using (await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly)) { }
        }

        cmd.CommandText = $"SELECT * FROM {table2}";
        // The second query will load RowDescription, which is a singleton on NpgsqlConnector
        // This shouldn't affect the first query, because we create a copy of RowDescription on prepare
        await using (await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly)) { }

        cmd.CommandText = $"SELECT * FROM {table1}";
        // If we indeed made a copy of RowDescription on prepare, we should get the column for the first query and not for the second
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo);
        var columns = await reader.GetColumnSchemaAsync();
        Assert.That(columns.Count, Is.EqualTo(1));
        Assert.That(columns[0].ColumnName, Is.EqualTo("foo"));
    }

    [Test]
    public async Task Auto_prepared_schema_only_replace()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 1;
            csb.AutoPrepareMinUsages = 5;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1";
        for (var i = 0; i < 5; i++)
        {
            await using (await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly)) { }
        }

        cmd.CommandText = "SELECT 2";
        for (var i = 0; i < 5; i++)
        {
            await using (await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly)) { }
        }
    }

    [Test]
    public async Task Auto_prepared_statement_invalidation()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        await using var connection = await dataSource.OpenConnectionAsync();
        var table = await CreateTempTable(connection, "foo int");

        await using var command = new NpgsqlCommand($"SELECT * FROM {table}", connection);
        for (var i = 0; i < 2; i++)
            await command.ExecuteNonQueryAsync();

        await connection.ExecuteNonQueryAsync($"ALTER TABLE {table} RENAME COLUMN foo TO bar");

        // Since we've changed the table schema, the next execution of the prepared statement will error with 0A000
        var exception = (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.FeatureNotSupported)); // cached plan must not change result type

        // However, Npgsql should invalidate the prepared statement in this case, so the next execution should work
        await Assert.DoesNotThrowAsync(() => command.ExecuteNonQueryAsync());

        // Other commands with the same SQL should use the replacing statement rather than prepare another one
        for (var i = 0; i < 2; i++)
            await connection.ExecuteNonQueryAsync(command.CommandText);
        Assert.That(connection.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(1));
    }

    [Test]
    public async Task Auto_prepared_statement_invalidation_in_batch_with_error_barriers()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();
        var table = await CreateTempTable(connection, "foo int");

        await using var batch = new NpgsqlBatch(connection)
        {
            EnableErrorBarriers = true,
            BatchCommands = { new($"SELECT * FROM {table}"), new("SELECT 2") }
        };
        await batch.ExecuteNonQueryAsync();

        await connection.ExecuteNonQueryAsync($"ALTER TABLE {table} RENAME COLUMN foo TO bar");

        // SELECT 2 is still prepared and gets consumed after the 0A000, so only the invalidated statement may be detached
        var exception = (await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.FeatureNotSupported));
        await Assert.DoesNotThrowAsync(() => batch.ExecuteNonQueryAsync());
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_with_bind_failure([Values] bool replaceExisting)
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 1;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        if (replaceExisting)
            Assert.That(await connection.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1));

        await using var command = new NpgsqlCommand("SELECT 1 / $1", connection) { Parameters = { new() { Value = 0 } } };

        // Parse succeeds, but planning during Bind fails (constant folding of 1 / 0), so we never get the RowDescription
        var exception = (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        // The next executions must not reuse the statement without a RowDescription (unexpected DataRow)
        command.Parameters[0].Value = 1;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1));
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1));
        Assert.That(connection.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(1));

        if (replaceExisting)
            Assert.That(await connection.ExecuteScalarAsync("SELECT 1"), Is.EqualTo(1));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_with_bind_failure_in_batch_with_error_barriers()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        // SELECT 2 is already prepared, so it's sent with just a Bind and its result is consumed after the error
        Assert.That(await connection.ExecuteScalarAsync("SELECT 2"), Is.EqualTo(2));

        await using var batch = new NpgsqlBatch(connection)
        {
            EnableErrorBarriers = true,
            BatchCommands =
            {
                new("SELECT 1 / $1") { Parameters = { new() { Value = 0 } } },
                new("SELECT 2")
            }
        };

        var exception = (await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        batch.BatchCommands[0].Parameters[0].Value = 1;
        for (var i = 0; i < 2; i++)
        {
            await using var reader = await batch.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(1));
            Assert.That(await reader.NextResultAsync());
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(2));
        }

        Assert.That(connection.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(2));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_duplicate_in_batch_with_bind_failure_and_error_barriers()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        await using var batch = new NpgsqlBatch(connection)
        {
            EnableErrorBarriers = true,
            BatchCommands =
            {
                new("SELECT 1 / $1") { Parameters = { new() { Value = 0 } } },
                new("SELECT 1 / $1") { Parameters = { new() { Value = 1 } } }
            }
        };

        // The first command fails before getting the RowDescription, but the error barrier lets the second one execute
        var exception = (await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        batch.BatchCommands[0].Parameters[0].Value = 1;
        for (var i = 0; i < 3; i++)
        {
            await using var reader = await batch.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(1));
            Assert.That(await reader.NextResultAsync());
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        }

        Assert.That(connection.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(1));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_with_cancellation_during_bind([Values] bool commandTimeout)
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        // Immutable, so a custom plan evaluates it while planning during Bind, before the RowDescription
        await connection.ExecuteNonQueryAsync("""
            CREATE FUNCTION pg_temp.slow_identity(int) RETURNS int IMMUTABLE LANGUAGE plpgsql
            AS $$ BEGIN IF $1 > 0 THEN PERFORM pg_sleep($1); END IF; RETURN $1; END $$
            """);
        await using var command = new NpgsqlCommand("SELECT pg_temp.slow_identity($1)", connection)
        {
            Parameters = { new() { Value = 5 } }
        };
        var numPrepared = connection.Connector!.PreparedStatementManager.NumPrepared;

        // The cancellation lands during Bind, so we get a 57014 instead of the RowDescription
        if (commandTimeout)
        {
            command.CommandTimeout = 1;
            await Assert.ThatAsync(() => command.ExecuteScalarAsync(), Throws.Exception
                .TypeOf<NpgsqlException>()
                .With.InnerException.TypeOf<TimeoutException>());
            command.CommandTimeout = 30;
        }
        else
        {
            using var cancellationSource = new CancellationTokenSource(500);
            await Assert.ThrowsAsync<OperationCanceledException>(() => command.ExecuteScalarAsync(cancellationSource.Token));
        }
        Assert.That(connection.FullState, Is.EqualTo(ConnectionState.Open));
        // The statement did get parsed before the cancellation
        Assert.That(connection.Connector.PreparedStatementManager.NumPrepared, Is.EqualTo(numPrepared + 1));

        // Auto-preparing an unrelated statement scans the slots, including the one of the cancelled statement
        Assert.That(await connection.ExecuteScalarAsync("SELECT 2"), Is.EqualTo(2));

        command.Parameters[0].Value = 0;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(0));
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(0));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_duplicate_in_batch_with_bind_failure([Values] bool errorBarrierAfterDuplicate)
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        // With the error barrier, SELECT 2 still gets consumed after the error
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new("SELECT 1 / $1") { Parameters = { new() { Value = 0 } } },
                new("SELECT 1 / $1") { Parameters = { new() { Value = 1 } }, AppendErrorBarrier = errorBarrierAfterDuplicate },
                new("SELECT 2")
            }
        };

        var exception = (await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        // The second command shares the statement which the first one failed to prepare, and must not execute it as is
        batch.BatchCommands.RemoveAt(0);
        for (var i = 0; i < 2; i++)
        {
            await using var reader = await batch.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(1));
            Assert.That(await reader.NextResultAsync());
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(2));
        }

        Assert.That(connection.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(2));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_duplicate_in_multi_statement_command_with_bind_failure()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        await using var command = new NpgsqlCommand("SELECT 1 / @p; SELECT 1 / @p", connection);
        command.Parameters.AddWithValue("p", 0);

        var exception = (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        command.Parameters[0].Value = 1;
        for (var i = 0; i < 2; i++)
        {
            await using var reader = await command.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(1));
            Assert.That(await reader.NextResultAsync());
            Assert.That(await reader.ReadAsync());
            Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        }

        Assert.That(connection.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(1));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_with_bind_failure_and_aborted_replacement()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        await using var preparedCommand = new NpgsqlCommand("SELECT 2 / $1", connection) { Parameters = { new() { Value = 1 } } };
        Assert.That(await preparedCommand.ExecuteScalarAsync(), Is.EqualTo(2));

        await using var command = new NpgsqlCommand("SELECT 1 / $1", connection) { Parameters = { new() { Value = 0 } } };
        var exception = (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        // SELECT 3 is planned to replace the invalidated statement, but the batch fails before that happens.
        // The invalidated statement must not become prepared again.
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new("SELECT 2 / $1") { Parameters = { new() { Value = 0 } } },
                new("SELECT 3")
            }
        };
        exception = (await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        command.Parameters[0].Value = 1;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1));
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(1));
        Assert.That(connection.Connector!.PreparedStatementManager.NumPrepared, Is.EqualTo(2));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Auto_prepare_with_bind_failure_is_replaced_in_same_slot([Values] bool emptySlot)
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 2;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection = await dataSource.OpenConnectionAsync();

        // The second command ends up invalidated in the second slot. The first slot is either empty or invalidated as well.
        await using var batch = new NpgsqlBatch(connection)
        {
            EnableErrorBarriers = true,
            BatchCommands =
            {
                new("SELECT 1 / $1") { Parameters = { new() { Value = emptySlot ? 1 : 0 } } },
                new("SELECT 2 / $1") { Parameters = { new() { Value = 0 } } }
            }
        };
        await Assert.ThatAsync(() => batch.ExecuteNonQueryAsync(), Throws.InstanceOf<NpgsqlException>());

        if (emptySlot)
        {
            // Explicit preparation moves the statement out of its auto-prepare slot
            await using var explicitCommand = new NpgsqlCommand("SELECT 1 / $1", connection)
            {
                Parameters = { new() { Value = 1, NpgsqlDbType = NpgsqlDbType.Integer } }
            };
            await explicitCommand.PrepareAsync();
        }

        await using var command = new NpgsqlCommand("SELECT 2 / $1", connection) { Parameters = { new() { Value = 1 } } };
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(2));

        // Fill and recycle the slots
        for (var i = 3; i < 6; i++)
            Assert.That(await connection.ExecuteScalarAsync($"SELECT {i}"), Is.EqualTo(i));
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(2));

        Assert.That(await connection.ExecuteScalarAsync("SELECT COUNT(*) FROM pg_prepared_statements WHERE name LIKE '\\_auto%'"),
            Is.EqualTo(2));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6391")]
    public async Task Reuse_batch_with_different_connectors_after_bind_failure([Values] bool errorBarriers)
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 1;
        });
        await using var connection1 = await dataSource.OpenConnectionAsync();
        await using var connection2 = await dataSource.OpenConnectionAsync();

        // The same statement name refers to different statements on the two connectors
        Assert.That(await connection1.ExecuteScalarAsync("SELECT 2"), Is.EqualTo(2));
        Assert.That(await connection2.ExecuteScalarAsync("SELECT 3"), Is.EqualTo(3));

        await using var batch = new NpgsqlBatch(connection1)
        {
            EnableErrorBarriers = errorBarriers,
            BatchCommands =
            {
                new("SELECT 1 / $1") { Parameters = { new() { Value = 0 } } },
                new("SELECT 2")
            }
        };
        var exception = (await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync()))!;
        Assert.That(exception.SqlState, Is.EqualTo(PostgresErrorCodes.DivisionByZero));

        // SELECT 2 is still attached to its statement on the first connector, and must not be executed with it on the second
        batch.Connection = connection2;
        batch.BatchCommands[0].Parameters[0].Value = 1;
        await using var reader = await batch.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync());
        Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        Assert.That(await reader.NextResultAsync());
        Assert.That(await reader.ReadAsync());
        Assert.That(reader.GetInt32(0), Is.EqualTo(2));
    }

    [Test, IssueLink("https://github.com/npgsql/npgsql/issues/6432")]
    public async Task Reuse_batch_with_different_connectors()
    {
        await using var dataSource = CreateDataSource(csb =>
        {
            csb.MaxAutoPrepare = 10;
            csb.AutoPrepareMinUsages = 2;
        });
        await using var batch = new NpgsqlBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SELECT 1"));
        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            batch.Connection = connection;

            for (var i = 0; i < 2; i++)
                await batch.ExecuteNonQueryAsync();
        }

        dataSource.Clear();

        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            batch.Connection = connection;
            await batch.ExecuteNonQueryAsync();
        }
    }

    void DumpPreparedStatements(NpgsqlConnection conn)
    {
        using var cmd = new NpgsqlCommand("SELECT name,statement FROM pg_prepared_statements", conn);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            Console.WriteLine($"{reader.GetString(0)}: {reader.GetString(1)}");
    }
}
