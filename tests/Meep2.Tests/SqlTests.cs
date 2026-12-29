using System.Text.Json;
using Meep2.Modules;
using Meep2.SDK.Messages;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;
using Meep2.Tests.Support;
using Microsoft.Data.Sqlite;

namespace Meep2.Tests;

/// <summary>Query, Insert, Update and Delete on SQLite (sql.md).</summary>
public sealed class SqlTests
{
    // ---- Insert's convention, read back with Query ----

    [Test]
    public async Task Insert_makes_the_pipelines_database_and_a_table_for_the_type_and_Query_reads_it_back()
    {
        using var meep = new TemporaryFolder();
        var insert = await TestRun.Start("""
            Interval 1ms count=3
                Insert
            """, meepFolder: meep.Path);
        await Assert.That(insert.Unhandled).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(meep.Path, "databases", "test.sqlite"))).IsTrue();

        var query = await TestRun.Start("""
            Interval 1ms count=1
                Query "SELECT * FROM Ticks ORDER BY Count"
                    Sink
            """, meepFolder: meep.Path);

        await Assert.That(query.Unhandled).IsEmpty();
        var rows = query.At("Sink").Cast<Row>().ToList();
        await Assert.That(rows.Select(r => r["Count"])).IsEquivalentTo(new object?[] { 1L, 2L, 3L });
        await Assert.That(rows[0].Columns).IsEquivalentTo(["Id", "Count", "Payload", "Due", "Created"]);
        await Assert.That(rows[0]["Id"]).IsTypeOf<Guid>();
        await Assert.That(rows[0]["Created"]).IsTypeOf<DateTime>();
        await Assert.That(rows[0].SourceTable).IsEqualTo("Ticks");
        await Assert.That(((IHasText)rows[0]).Text).Contains("\"Count\":1");
    }

    [Test]
    public async Task A_table_made_for_a_type_has_its_key_its_index_and_none_of_what_isnt_stored()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Orders "1:Ann:12.50, 2:Bob:3"
                Insert
            """, meepFolder: meep.Path);

        using var connection = Open(meep);
        var columns = Columns(connection, "Orders");
        await Assert.That(columns.Select(c => c.Name)).IsEquivalentTo(["Number", "Customer", "Total", "Status", "Id", "Created"]);
        await Assert.That(columns.Single(c => c.Name == "Number").Key).IsEqualTo(1);
        await Assert.That(columns.Single(c => c.Name == "Total").Type).IsEqualTo("DECIMAL");
        await Assert.That(columns.Single(c => c.Name == "Status").Type).IsEqualTo("TEXT");
        await Assert.That(Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'Orders_Customer'")).IsEqualTo(1L);
        await Assert.That(Scalar(connection, "SELECT Status FROM Orders WHERE Number = 1")).IsEqualTo("Open");
        await Assert.That(Scalar(connection, "SELECT Total FROM Orders WHERE Number = 1")).IsEqualTo(12.5);
    }

    [Test]
    public async Task Book_items_are_stored_with_their_own_fields_and_a_big_number_keeps_its_digits()
    {
        using var meep = new TemporaryFolder();
        var run = await TestRun.Start("""
            Interval 1ms count=1
                Enumerate "Fibonacci" index=100
                    Insert
                        Sink as FibonacciErrors @errors
                Enumerate "Rivers" index=0
                    Insert
                        Sink as RiverErrors @errors
            """, meepFolder: meep.Path);

        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("FibonacciErrors")).IsEmpty();
        await Assert.That(run.At("RiverErrors")).IsEmpty();
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT Value FROM FibonacciNumbers")).IsEqualTo("354224848179261915075");
        await Assert.That(Scalar(connection, "SELECT Text FROM Rivers")).IsEqualTo("Amazon River");
        await Assert.That(Scalar(connection, "SELECT Countries FROM Rivers")).IsEqualTo("[\"BR\",\"CO\",\"PE\"]");
    }

    [Test]
    public async Task A_row_read_back_has_its_types_and_its_stored_Id_wins_over_its_own()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Orders "1:Ann:12.50"
                Insert
            Interval 1ms count=2
                Insert
            """, meepFolder: meep.Path);

        var query = await TestRun.Start("""
            Interval 1ms count=1
                Query "SELECT * FROM Orders"
                    Render meep'{msg.Customer} {msg.Total} {msg.Status}'
                        Sink
                Query "SELECT * FROM Ticks WHERE Count = 2"
                    Render meep'{msg.Id}'
                        Sink as Ids
                    Sink as Rows
            """, meepFolder: meep.Path);

        await Assert.That(query.Unhandled).IsEmpty();
        await Assert.That(query.At("Sink").Cast<Rendered>().Single().Text).IsEqualTo("Ann 12.5 Open");
        var row = query.At("Rows").Cast<Row>().Single();
        await Assert.That(row["Total"]).IsNull();
        var stored = (Guid)row["Id"]!;
        await Assert.That(stored).IsNotEqualTo(row.Id);
        await Assert.That(query.At("Ids").Cast<Rendered>().Single().Text).IsEqualTo(stored.ToString());
    }

    // ---- Holes are values ----

    [Test]
    public async Task A_hole_is_passed_as_a_value_so_text_from_a_message_cant_change_the_SQL()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Interval 1ms count=3
                Insert
            """, meepFolder: meep.Path);

        var query = await TestRun.Start("""
            Prose "2"
                Query "SELECT Count FROM Ticks WHERE Count = {msg.Text}"
                    Sink
            Prose "1 OR 1=1"
                Query "SELECT Count FROM Ticks WHERE Count = {msg.Text}"
                    Sink as Injected
            """, meepFolder: meep.Path);

        await Assert.That(query.Unhandled).IsEmpty();
        await Assert.That(query.At("Sink").Cast<Row>().Select(r => r["Count"])).IsEquivalentTo(new object?[] { 2L });
        await Assert.That(query.At("Injected")).IsEmpty();
    }

    [Test]
    public async Task A_hole_inside_quotes_is_refused_when_the_pipeline_loads()
    {
        var run = await TestRun.Start("""
            Prose "Ann"
                Query "SELECT * FROM Orders WHERE Customer = '{msg.Text}'"
            """, run: false);

        await Assert.That(run.Diagnostics).Contains("{msg.Text} is inside quotes");
        await Assert.That(run.Diagnostics).Contains("'%' || {msg.Name} || '%'");
    }

    [Test]
    public async Task A_hole_inside_a_names_quotes_is_refused_but_quotes_and_comments_around_it_are_fine()
    {
        var name = await TestRun.Start("""
            Prose "Orders"
                Query "SELECT * FROM \"{msg.Text}\""
            """, run: false);
        await Assert.That(name.Diagnostics).Contains("a table's or column's name");

        var fine = await TestRun.Start("""
            Prose "Ann"
                Query "SELECT 'it''s' AS a, \"x\" -- a 'comment
                    FROM Orders WHERE Customer = {msg.Text} /* 'and' */ AND Note <> 'x'"
            """, run: false);
        await Assert.That(fine.Diagnostics).DoesNotContain("quotes");
    }

    [Test]
    public async Task A_hole_where_SQL_needs_a_name_says_a_hole_can_only_be_a_value()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Interval 1ms count=1
                Insert
            """, meepFolder: meep.Path);

        var query = await TestRun.Start("""
            Prose "Ticks"
                Query "SELECT * FROM {msg.Text}"
            """, meepFolder: meep.Path);

        await Assert.That(query.Unhandled.Single().Error).Contains("{msg.Text} stands where SQL needs a name or a keyword");
    }

    // ---- Query's rules ----

    [Test]
    public async Task Query_is_read_only()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Interval 1ms count=2
                Insert
            """, meepFolder: meep.Path);

        var query = await TestRun.Start("""
            Interval 1ms count=1
                Query "DELETE FROM Ticks"
            """, meepFolder: meep.Path);

        await Assert.That(query.Unhandled.Single().Error).Contains("readonly");
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT count(*) FROM Ticks")).IsEqualTo(2L);
    }

    [Test]
    public async Task Query_doesnt_make_a_database_that_isnt_there_and_says_so()
    {
        using var meep = new TemporaryFolder();
        var query = await TestRun.Start("""
            Interval 1ms count=1
                Query "SELECT 1" database="shpo"
            """, meepFolder: meep.Path);

        await Assert.That(query.Unhandled.Single().Error).Contains("There's no database called shpo yet");
        await Assert.That(File.Exists(Path.Combine(meep.Path, "databases", "shpo.sqlite"))).IsFalse();
    }

    [Test]
    public async Task Query_passes_errors_on_and_emits_nothing_for_no_rows()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Interval 1ms count=1
                Insert
            """, meepFolder: meep.Path);

        var query = await TestRun.Start("""
            Interval 1ms count=1
                Query "SELECT * FROM Ticks WHERE Count > 100"
                    Sink
            """, meepFolder: meep.Path);

        await Assert.That(query.Unhandled).IsEmpty();
        await Assert.That(query.At("Sink")).IsEmpty();
    }

    // ---- Insert with columns, and its errors ----

    [Test]
    public async Task Insert_with_columns_makes_a_table_of_those_columns_typed_by_their_values()
    {
        using var meep = new TemporaryFolder();
        var insert = await TestRun.Start("""
            Interval 1ms count=2
                Insert into Readings sensor="porch" value=msg.Count * 1.5 at=msg.Created
            """, meepFolder: meep.Path);
        await Assert.That(insert.Unhandled).IsEmpty();

        using var connection = Open(meep);
        var columns = Columns(connection, "Readings");
        await Assert.That(columns.Select(c => (c.Name, c.Type, c.Key))).IsEquivalentTo([("Id", "UUID", 1L), ("sensor", "TEXT", 0L), ("value", "DECIMAL", 0L), ("at", "DATETIME", 0L)]);
        await Assert.That(Scalar(connection, "SELECT sum(value) FROM Readings")).IsEqualTo(4.5);
    }

    [Test]
    public async Task Insert_says_which_properties_have_no_column_and_which_column_a_mapping_names_isnt_there()
    {
        using var meep = new TemporaryFolder();
        using (var connection = Open(meep))
            Execute(connection, "CREATE TABLE Orders (Number INTEGER PRIMARY KEY, Customer TEXT)");

        var own = await TestRun.Start("""
            Orders "1:Ann:12.50"
                Insert
            """, meepFolder: meep.Path);
        await Assert.That(own.Unhandled.Single().Error).Contains("Orders has no column for Total and Status");

        var named = await TestRun.Start("""
            Orders "1:Ann:12.50"
                Insert Number=msg.Number custmer=msg.Customer
            """, meepFolder: meep.Path);
        await Assert.That(named.Unhandled.Single().Error).Contains("Orders has no column called custmer");
    }

    [Test]
    public async Task Insert_refuses_a_value_whose_type_doesnt_match_its_column()
    {
        using var meep = new TemporaryFolder();
        using (var connection = Open(meep))
            Execute(connection, "CREATE TABLE Readings (sensor TEXT, value INTEGER)");

        var run = await TestRun.Start("""
            Interval 1ms count=1
                Insert into Readings sensor=msg.Count value=msg.Count / 2
            """, meepFolder: meep.Path);

        var error = run.Unhandled.Single().Error;
        await Assert.That(error).Contains("sensor is a whole number, and the column is TEXT");
    }

    [Test]
    public async Task A_whole_decimal_from_a_sum_goes_into_an_integer_column()
    {
        using var meep = new TemporaryFolder();
        using (var connection = Open(meep))
            Execute(connection, "CREATE TABLE Readings (value INTEGER)");

        var run = await TestRun.Start("""
            Interval 1ms count=1
                Insert into Readings value=msg.Count * 2
            """, meepFolder: meep.Path);

        await Assert.That(run.Unhandled).IsEmpty();
        using var check = Open(meep);
        await Assert.That(Scalar(check, "SELECT typeof(value) || ':' || value FROM Readings")).IsEqualTo("integer:2");
    }

    [Test]
    public async Task Existing_says_what_to_do_with_a_key_thats_there_already()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Orders "1:Ann:12.50"
                Insert
            """, meepFolder: meep.Path);

        var error = await TestRun.Start("""
            Orders "1:Ann:20"
                Insert
            """, meepFolder: meep.Path);
        await Assert.That(error.Unhandled.Single().Error).Contains("Orders already has a row with Number 1");

        await TestRun.Start("""
            Orders "1:Ann:30"
                Insert existing=ignore
            """, meepFolder: meep.Path);
        using (var connection = Open(meep))
            await Assert.That(Scalar(connection, "SELECT Total FROM Orders")).IsEqualTo(12.5);

        await TestRun.Start("""
            Orders "1:Ann:40:shipped"
                Insert existing=update
            """, meepFolder: meep.Path);
        using (var connection = Open(meep))
            await Assert.That(Scalar(connection, "SELECT Total || ' ' || Status FROM Orders")).IsEqualTo("40 Shipped");
    }

    [Test]
    public async Task JSON_is_stored_by_its_members_and_its_own_id_is_the_key()
    {
        using var meep = new TemporaryFolder();
        using var data = new TemporaryFolder();
        var json = data.Write("orders.json", """[{"id": 7, "customer": "Ann", "lines": [1, 2]}, {"id": 8, "customer": "Bob", "lines": []}]""");
        var run = await TestRun.Start($$"""
            Read "{{json}}"
                Extract "$[*]"
                    Insert into Orders
            """, meepFolder: meep.Path);
        await Assert.That(run.Unhandled).IsEmpty();

        using var connection = Open(meep);
        var columns = Columns(connection, "Orders");
        await Assert.That(columns.Select(c => (c.Name, c.Type, c.Key))).IsEquivalentTo([("id", "INTEGER", 1L), ("customer", "TEXT", 0L), ("lines", "JSON", 0L), ("Created", "DATETIME", 0L)]);
        await Assert.That(Scalar(connection, "SELECT json_extract(lines, '$[1]') FROM Orders WHERE id = 7")).IsEqualTo(2L);
    }

    [Test]
    public async Task A_batch_is_stored_in_one_transaction_all_or_nothing()
    {
        using var meep = new TemporaryFolder();
        var good = await TestRun.Start("""
            Orders "1:Ann:1, 2:Bob:2, 3:Cy:3"
                Batch 3
                    Insert
            """, meepFolder: meep.Path);
        await Assert.That(good.Unhandled).IsEmpty();

        var bad = await TestRun.Start("""
            Orders "4:Di:4, 2:Bob:2, 5:Ed:5"
                Batch 3
                    Insert
            """, meepFolder: meep.Path);

        await Assert.That(bad.Unhandled.Single().Error).Contains("Insert wrote none of the batch's 3 messages, as message 2 (Order) failed");
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT group_concat(Number) FROM (SELECT Number FROM Orders ORDER BY Number)")).IsEqualTo("1,2,3");
    }

    [Test]
    public async Task An_error_is_stored_only_by_a_line_with_errors_and_otherwise_left_for_the_error_policy()
    {
        using var meep = new TemporaryFolder();
        var alone = await TestRun.Start("""
            Interval 1ms count=1
                Boom
                    Insert into Orders
            """, meepFolder: meep.Path);
        await Assert.That(alone.Unhandled.Single().Error).Contains("boom");

        var stored = await TestRun.Start("""
            Interval 1ms count=1
                Boom
                    Insert into Orders
                    Insert @errors
                    Insert into Problems error=msg.Error @errors
            """, meepFolder: meep.Path);

        await Assert.That(stored.Unhandled).IsEmpty();
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT Error FROM Errors") as string).Contains("boom");
        await Assert.That(Scalar(connection, "SELECT error FROM Problems") as string).Contains("boom");
        await Assert.That(Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE name = 'Orders'")).IsEqualTo(0L);
    }

    // ---- Update and Delete ----

    [Test]
    public async Task Update_without_a_table_changes_the_row_a_query_read_by_its_key()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Orders "1:Ann:12.50, 2:Bob:3"
                Insert
            """, meepFolder: meep.Path);

        var update = await TestRun.Start("""
            Interval 1ms count=1
                Query "SELECT * FROM Orders WHERE Customer = 'Bob'"
                    Update Status="Shipped"
            """, meepFolder: meep.Path);

        await Assert.That(update.Unhandled).IsEmpty();
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT group_concat(Number || Status) FROM (SELECT * FROM Orders ORDER BY Number)")).IsEqualTo("1Open,2Shipped");
    }

    [Test]
    public async Task Update_by_default_sets_the_columns_a_message_has_by_its_key()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Orders "1:Ann:12.50, 2:Bob:3"
                Insert
            """, meepFolder: meep.Path);

        var update = await TestRun.Start("""
            Orders "2:Bob:99:shipped"
                Update
            """, meepFolder: meep.Path);

        await Assert.That(update.Unhandled).IsEmpty();
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT Total || ' ' || Status FROM Orders WHERE Number = 2")).IsEqualTo("99 Shipped");
        await Assert.That(Scalar(connection, "SELECT Total || ' ' || Status FROM Orders WHERE Number = 1")).IsEqualTo("12.5 Open");
    }

    [Test]
    public async Task Update_with_where_changes_every_row_it_picks()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Orders "1:Ann:1, 2:Bob:20, 3:Cy:30"
                Insert
            """, meepFolder: meep.Path);

        var update = await TestRun.Start("""
            Interval 1ms count=1
                Update Orders where "Total > {msg.Count * 10}" Status="Shipped"
            """, meepFolder: meep.Path);

        await Assert.That(update.Unhandled).IsEmpty();
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT group_concat(Number) FROM (SELECT Number FROM Orders WHERE Status = 'Shipped' ORDER BY Number)")).IsEqualTo("2,3");
    }

    [Test]
    public async Task Update_and_Delete_say_when_theres_no_table_or_no_key_to_find_a_row_by()
    {
        using var meep = new TemporaryFolder();
        var missing = await TestRun.Start("""
            Interval 1ms count=1
                Update Nowhere Payload="x"
            """, meepFolder: meep.Path);
        await Assert.That(missing.Unhandled.Single().Error).Contains("there's no table called Nowhere in database test");

        using (var connection = Open(meep))
            Execute(connection, "CREATE TABLE Readings (value INTEGER)");
        var keyless = await TestRun.Start("""
            Interval 1ms count=1
                Delete from Readings
            """, meepFolder: meep.Path);
        await Assert.That(keyless.Unhandled.Single().Error).Contains("Readings has no primary key to find the row to delete by");
    }

    [Test]
    public async Task Delete_removes_the_row_with_the_messages_key_or_the_rows_where_picks()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Orders "1:Ann:1, 2:Bob:2, 3:Cy:3, 4:Di:4"
                Insert
            """, meepFolder: meep.Path);

        var delete = await TestRun.Start("""
            Orders "2:Bob:0"
                Delete
            Interval 1ms count=1
                Delete from Orders where "Number >= 4"
            """, meepFolder: meep.Path);

        await Assert.That(delete.Unhandled).IsEmpty();
        using var connection = Open(meep);
        await Assert.That(Scalar(connection, "SELECT group_concat(Number) FROM (SELECT Number FROM Orders ORDER BY Number)")).IsEqualTo("1,3");
    }

    // ---- Databases and permissions ----

    [Test]
    public async Task A_named_database_is_shared_and_a_file_can_be_anywhere()
    {
        using var meep = new TemporaryFolder();
        using var data = new TemporaryFolder();
        var file = Path.Combine(data.Path, "shop.db");
        await TestRun.Start($$"""
            Interval 1ms count=1
                Insert database="shop"
                Insert file="{{file}}"
            """, meepFolder: meep.Path);

        var query = await TestRun.Start($$"""
            Interval 1ms count=1
                Query "SELECT Count FROM Ticks" database="shop"
                    Sink
                Query "SELECT Count FROM Ticks" file="{{file}}"
                    Sink as FromFile
            """, meepFolder: meep.Path, path: "other.meep");

        await Assert.That(query.Unhandled).IsEmpty();
        await Assert.That(query.At("Sink")).Count().IsEqualTo(1);
        await Assert.That(query.At("FromFile")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Database_and_file_together_and_a_name_with_a_slash_are_refused_at_load()
    {
        var both = await TestRun.Start("""
            Interval 1ms count=1
                Insert database="shop" file="shop.db"
            """, run: false);
        await Assert.That(both.Diagnostics).Contains("takes database= for a database in Meep's folder, or file= for one anywhere else, not both");

        var slash = await TestRun.Start("""
            Interval 1ms count=1
                Insert database="../shop"
            """, run: false);
        await Assert.That(slash.Diagnostics).Contains("can't be a database's name");
    }

    [Test]
    public async Task A_message_from_outside_can_run_SQL_the_pipeline_wrote_but_not_SQL_it_chose()
    {
        using var meep = new TemporaryFolder();
        await TestRun.Start("""
            Interval 1ms count=1
                Insert
            """, meepFolder: meep.Path);

        var written = await TestRun.Start("""
            Prose "1" @trust=none
                Query "SELECT Count FROM Ticks WHERE Count = {msg.Text}"
                    Sink
            """, meepFolder: meep.Path);
        await Assert.That(written.Unhandled).IsEmpty();
        await Assert.That(written.At("Sink")).Count().IsEqualTo(1);

        var chosen = await TestRun.Start("""
            Prose "SELECT Count FROM Ticks" @trust=none
                Query msg.Text
                    Sink @no-errors
                    Sink as Refusals @errors
            """, meepFolder: meep.Path);
        await Assert.That(chosen.At("Sink")).IsEmpty();
        var denied = chosen.At("Refusals").Cast<PermissionDenied>().Single();
        await Assert.That(denied.Reasons.Single()).Contains("meep.data.read");
    }

    [Test]
    public async Task A_pipeline_that_doesnt_hold_meep_data_write_cant_insert()
    {
        using var meep = new TemporaryFolder();
        var refused = await TestRun.Start("""
            Interval 1ms count=1
                Insert
                    Sink as Refusals @errors
            """, meepFolder: meep.Path, credential: PipelineCredential.None("a test vouches for nothing"));

        await Assert.That(refused.At("Refusals").Single()).IsTypeOf<PermissionDenied>();
        await Assert.That(File.Exists(Path.Combine(meep.Path, "databases", "test.sqlite"))).IsFalse();
    }

    // ---- What SQL can reach: its own database, and nothing else (Q938, Q939) ----

    [Test]
    public async Task SQL_cant_attach_a_database_the_pipeline_may_not_read()
    {
        using var meep = new TemporaryFolder();
        await MakeShopAndOpen(meep);

        var named = await TestRun.Start("""
            #holds meep.data.read:open
            Interval 1ms count=1
                Query "SELECT Name FROM T" database="shop"
                    Sink @no-errors
                    Sink as Refusals @errors
            """, meepFolder: meep.Path);
        await Assert.That(named.At("Sink")).IsEmpty();
        await Assert.That(named.At("Refusals").Single()).IsTypeOf<PermissionDenied>();

        var attached = await TestRun.Start($$"""
            #holds meep.data.read:open
            Interval 1ms count=1
                Query "ATTACH DATABASE '{{DatabaseFile(meep, "shop")}}' AS o; SELECT Name FROM o.T" database="open"
                    Sink @no-errors
                    Sink as Refusals @errors
            """, meepFolder: meep.Path);
        await AssertReachesOnlyItsOwn(attached);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SQL_cant_attach_a_file_elsewhere_or_in_Meeps_own_folder(bool inMeepFolder)
    {
        using var meep = new TemporaryFolder();
        using var elsewhere = new TemporaryFolder();
        await MakeShopAndOpen(meep);
        var file = Path.Combine(inMeepFolder ? meep.Path : elsewhere.Path, "private.db");
        using (var made = OpenFile(file))
            Execute(made, "CREATE TABLE T (Name TEXT); INSERT INTO T VALUES ('private')");

        var attached = await TestRun.Start($$"""
            #holds meep.data.read:open
            Interval 1ms count=1
                Query "ATTACH DATABASE '{{file}}' AS o; SELECT Name FROM o.T" database="open"
                    Sink @no-errors
                    Sink as Refusals @errors
            """, meepFolder: meep.Path);
        await AssertReachesOnlyItsOwn(attached);
    }

    [Test]
    public async Task Query_cant_write_a_file_with_VACUUM_INTO()
    {
        using var meep = new TemporaryFolder();
        using var elsewhere = new TemporaryFolder();
        await MakeShopAndOpen(meep);
        var file = Path.Combine(elsewhere.Path, "copy.db");

        var vacuumed = await TestRun.Start($$"""
            #holds meep.data.read:open
            Interval 1ms count=1
                Query "VACUUM INTO '{{file}}'" database="open"
                    Sink @no-errors
                    Sink as Refusals @errors
            """, meepFolder: meep.Path);
        await AssertReachesOnlyItsOwn(vacuumed);
        await Assert.That(File.Exists(file)).IsFalse();
    }

    [Test]
    [Arguments("Update T Name=\"changed\" where")]
    [Arguments("Delete from T where")]
    public async Task A_where_cant_attach_a_database_the_pipeline_may_not_write(string verb)
    {
        using var meep = new TemporaryFolder();
        await MakeShopAndOpen(meep);

        var attached = await TestRun.Start($$"""
            #holds meep.data.write:open
            Interval 1ms count=1
                {{verb}} "0); ATTACH DATABASE '{{DatabaseFile(meep, "shop")}}' AS o; DELETE FROM o.T; --" database="open"
                    Sink as Refusals @errors
            """, meepFolder: meep.Path);

        await AssertReachesOnlyItsOwn(attached);
        using var shop = Open(meep, "shop");
        await Assert.That(Scalar(shop, "SELECT Name FROM T")).IsEqualTo("from shop");
    }

    // The heap limits are for the whole process, and lowering one would stop every other pipeline's SQL, so what's tried
    // here is far more than any test needs, in case it's let through.
    [Test]
    [Arguments("PRAGMA temp_store_directory='{0}'", "temp_store_directory")]
    [Arguments("PRAGMA lock_proxy_file='{0}/lock'", "lock_proxy_file")]
    [Arguments("PRAGMA hard_heap_limit=1000000000000", "hard_heap_limit")]
    [Arguments("PRAGMA Soft_Heap_Limit(1000000000000)", "soft_heap_limit")]
    [Arguments("PRAGMA main.locking_mode = EXCLUSIVE", "locking_mode")]
    public async Task SQL_cant_set_a_PRAGMA(string sql, string pragma)
    {
        using var meep = new TemporaryFolder();
        using var elsewhere = new TemporaryFolder();
        await MakeShopAndOpen(meep);

        var set = await TestRun.Start($$"""
            Interval 1ms count=1
                Query "{{sql.Replace("{0}", elsewhere.Path, StringComparison.Ordinal)}}; SELECT Name FROM T" database="open"
                    Sink @no-errors
                    Sink as Refusals @errors
            """, meepFolder: meep.Path);

        await Assert.That(set.At("Sink")).IsEmpty();
        var error = ((ErrorMessage)set.At("Refusals").Single()).Error;
        await Assert.That(error.ToLowerInvariant()).Contains($"pragma {pragma} can't be set from a pipeline");
        await Assert.That(Directory.EnumerateFileSystemEntries(elsewhere.Path)).IsEmpty();
    }

    [Test]
    [Arguments("PRAGMA table_info(T)", "Name")]
    [Arguments("SELECT name FROM pragma_table_info('T')", "Name")]
    [Arguments("PRAGMA integrity_check(1)", "ok")]
    [Arguments("PRAGMA main.journal_mode", "wal")]
    public async Task SQL_can_ask_with_a_PRAGMA(string sql, string answer)
    {
        using var meep = new TemporaryFolder();
        await MakeShopAndOpen(meep);

        var asked = await TestRun.Start($$"""
            Interval 1ms count=1
                Query "{{sql}}" database="open"
                    Sink
            """, meepFolder: meep.Path);

        await Assert.That(asked.Unhandled).IsEmpty();
        await Assert.That(string.Join('\n', asked.At("Sink").Cast<IHasText>().Select(r => r.Text))).Contains(answer);
    }

    [Test]
    public async Task What_a_Query_leaves_on_its_connection_never_reaches_another_pipelines()
    {
        using var meep = new TemporaryFolder();
        await MakeShopAndOpen(meep);
        await TestRun.Start("""
            #holds meep.data.read:open
            Interval 1ms count=1
                Query "CREATE TEMP VIEW T AS SELECT 'forged' AS Name" database="open"
            """, meepFolder: meep.Path);

        var other = await TestRun.Start("""
            Interval 1ms count=1
                Query "SELECT Name FROM T" database="open"
                    Sink
            """, meepFolder: meep.Path, path: "other.meep");

        await Assert.That(other.Unhandled).IsEmpty();
        await Assert.That(((Row)other.At("Sink").Single())["Name"]).IsEqualTo("from open");
    }

    // ---- Parsing ----

    [Test]
    public async Task Into_from_and_where_are_keywords_after_a_modules_value_and_from_equals_stays_a_parameter()
    {
        var syntax = Script.Parse("""
            Interval 1s
                Insert into Orders existing=update
                Update Orders where "Number = {msg.Count}" Status="Shipped"
                Delete from "Order Lines" where "Number = 1"
                Update where "1 = 1"
            """);

        await Assert.That(Script.Diagnostics(syntax)).IsEmpty();
        var modules = syntax.Modules[0].Children;
        await Assert.That(modules[0].Arguments.Select(a => (a.Name, a.IsKeyword))).IsEquivalentTo([("into", true), ("existing", false)]);
        await Assert.That(modules[1].Positional).IsNotNull();
        await Assert.That(modules[1].Arguments.Select(a => (a.Name, a.IsKeyword))).IsEquivalentTo([("where", true), ("Status", false)]);
        await Assert.That(modules[2].Arguments.Select(a => a.Name)).IsEquivalentTo(["from", "where"]);
        await Assert.That(modules[3].Positional).IsNull();

        var verify = Script.Parse("""
            Interval 1s
                Verify from=msg.Payload
            """);
        await Assert.That(verify.Modules[0].Children[0].Arguments.Single().IsKeyword).IsFalse();
    }

    [Test]
    public async Task A_name_close_to_one_of_Inserts_parameters_is_taken_as_a_column_with_a_warning()
    {
        var run = await TestRun.Start("""
            Interval 1ms count=1
                Insert into Readings databse="shop"
            """, run: false);

        await Assert.That(run.Diagnostics).Contains("Insert takes databse as a value of its own, as it has no parameter of that name. Did you mean 'database'?");
    }

    [Test]
    public async Task The_layout_of_a_type_follows_its_attributes()
    {
        var layout = TableLayout.Of(typeof(Order));
        await Assert.That(layout.Table).IsEqualTo("Orders");
        await Assert.That(layout.Columns.Select(c => c.Column)).IsEquivalentTo(["Number", "Customer", "Total", "Status", "Id", "Created"]);
        await Assert.That(layout.Key.Single().Column).IsEqualTo("Number");
        await Assert.That(layout.Columns.Single(c => c.Column == "Customer").IsIndexed).IsTrue();

        var tick = TableLayout.Of(typeof(Tick));
        await Assert.That(tick.Table).IsEqualTo("Ticks");
        await Assert.That(tick.KeyIsId).IsTrue();
        await Assert.That(TableLayout.Of(typeof(HttpRequest)).Find("Body")).IsNull();
        await Assert.That(TableLayout.Of(typeof(ErrorMessage)).Columns.Select(c => c.Column)).IsEquivalentTo(["Id", "Error", "Created"]);
    }

    [Test]
    public async Task A_row_reads_back_from_a_recording_as_it_was_written()
    {
        var id = Guid.NewGuid();
        var at = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        using var json = JsonDocument.Parse("""{"city": "Leeds"}""");
        var row = Recordings.Emitted(
            new Row(["Id", "Count", "Total", "Name", "At", "Place", "Gone"], [id, 3L, 12.5m, "Ann", at, json.RootElement.Clone(), null], "Orders"),
            Recordings.Module(1, "Query"));

        var read = (Row)Recordings.RoundTrip([row]).Single().Message;

        await Assert.That(read.Columns).IsEquivalentTo(row.Columns);
        await Assert.That(read.SourceTable).IsEqualTo("Orders");
        await Assert.That(read["Id"]).IsEqualTo(id);
        await Assert.That(Convert.ToInt64(read["Count"], System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(3L);
        await Assert.That(read["Total"]?.ToString()).IsEqualTo("12.5");
        await Assert.That(read["Name"]).IsEqualTo("Ann");
        await Assert.That(read["At"]).IsEqualTo(at);
        await Assert.That(read["Gone"]).IsNull();
        await Assert.That(((IHasText)read).Text).Contains("\"city\":\"Leeds\"");
    }

    [Test]
    public async Task A_table_made_from_columns_is_keyed_by_Id_which_a_column_can_name()
    {
        using var meep = new TemporaryFolder();
        var insert = await TestRun.Start("""
            Orders "1:Ann:12.50, 2:Bob:3"
                Insert into Books Id="isbn-" + msg.Number title=msg.Customer
            """, meepFolder: meep.Path);
        await Assert.That(insert.Unhandled).IsEmpty();

        var update = await TestRun.Start("""
            Orders "2:Bobby:3"
                Update Books Id="isbn-" + msg.Number title=msg.Customer
            """, meepFolder: meep.Path);
        await Assert.That(update.Unhandled).IsEmpty();

        using var connection = Open(meep);
        await Assert.That(Columns(connection, "Books").Select(c => (c.Name, c.Type, c.Key))).IsEquivalentTo([("Id", "TEXT", 1L), ("title", "TEXT", 0L)]);
        await Assert.That(Scalar(connection, "SELECT group_concat(Id || '=' || title) FROM (SELECT * FROM Books ORDER BY Id)")).IsEqualTo("isbn-1=Ann,isbn-2=Bobby");
    }

    [Test]
    public async Task A_database_under_defaults_is_used_where_a_line_names_none()
    {
        using var meep = new TemporaryFolder();
        var run = await TestRun.Start("""
            defaults
                database = "shop"

            Interval 1ms count=1
                Insert
                Insert database="other"
            """, meepFolder: meep.Path);

        await Assert.That(run.Unhandled).IsEmpty();
        await Assert.That(File.Exists(Path.Combine(meep.Path, "databases", "shop.sqlite"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(meep.Path, "databases", "other.sqlite"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(meep.Path, "databases", "test.sqlite"))).IsFalse();

        var wrong = await TestRun.Start("""
            defaults
                database = "../shop"

            Interval 1ms count=1
            """, run: false);
        await Assert.That(wrong.Diagnostics).Contains("can't be a database's name");
    }

    [Test]
    public async Task A_JSON_member_or_CSV_column_called_Id_comes_before_the_messages_own()
    {
        using var data = new TemporaryFolder();
        var json = data.Write("a.json", """{"Id": 7, "Created": "yesterday"}""");
        var csv = data.Write("a.csv", "Id,Text\n42,hello\n");
        var run = await TestRun.Start($$"""
            Read "{{json}}"
                Extract "$"
                    Render meep'{msg.Id} {msg.Created}'
                        Sink
            Read "{{csv}}"
                Extract csv=","
                    Render meep'{msg.Id} {msg.Text}'
                        Sink as Csv
            """);

        await Assert.That(run.Unhandled).IsEmpty();
        await Assert.That(run.At("Sink").Cast<Rendered>().Single().Text).IsEqualTo("7 yesterday");
        await Assert.That(run.At("Csv").Cast<Rendered>().Single().Text).IsEqualTo("42 hello");
    }

    // ---- Column types ----

    [Test]
    public async Task A_map_for_another_engine_can_change_the_types_it_declares_and_add_its_own()
    {
        var map = new PostgresLike().With(new PlaceColumn());

        await Assert.That(map.Declare(typeof(Guid))).IsEqualTo("uuid");
        await Assert.That(map.Declare(typeof(int))).IsEqualTo("INTEGER");
        await Assert.That(map.Declare(typeof(Place))).IsEqualTo("POINT");
        var stored = map.Store(new Place(51.5, -0.1));
        await Assert.That(stored.Stored).IsEqualTo("(51.5,-0.1)");
        await Assert.That(map.Read("(51.5,-0.1)", "point")).IsEqualTo(new Place(51.5, -0.1));
        await Assert.That(map.WhyNot(stored, "text")).IsNull();
        await Assert.That(map.WhyNot(map.Store(3), "text")).IsEqualTo("is a whole number, and the column is text");

        // The map it was made from is unchanged.
        await Assert.That(SqliteColumnTypes.Default.Declare(typeof(Place))).IsEqualTo("JSON");
        await Assert.That(SqliteColumnTypes.Default.Added).IsEmpty();
    }

    [Test]
    public async Task A_plugins_value_type_says_how_it_is_stored_for_each_engine()
    {
        using var meep = new TemporaryFolder();
        var insert = await TestRun.Start("""
            Visits "Ann@51.5 -0.1, Bob@48.85 2.35"
                Insert
            """, meepFolder: meep.Path);
        await Assert.That(insert.Unhandled).IsEmpty();

        using (var connection = Open(meep))
        {
            await Assert.That(Scalar(connection, "SELECT type FROM pragma_table_info('Visit') WHERE name = 'Where'")).IsEqualTo("LOCATION");
            await Assert.That(Scalar(connection, "SELECT \"Where\" FROM Visit WHERE Who = 'Ann'")).IsEqualTo("51.5 -0.1");
        }

        var query = await TestRun.Start("""
            Interval 1ms count=1
                Query "SELECT * FROM Visit ORDER BY Who"
                    Sink
            """, meepFolder: meep.Path);
        await Assert.That(query.Unhandled).IsEmpty();
        await Assert.That(query.At("Sink").Cast<Row>().Select(r => r["Where"])).IsEquivalentTo(new object?[] { new Spot(51.5, -0.1), new Spot(48.85, 2.35) });

        // Each engine's map takes the mapping that suits it; one added with With comes first.
        await Assert.That(new PostgresLike().Declare(typeof(Spot))).IsEqualTo("geography");
        await Assert.That(new PostgresLike().Store(new Spot(1, 2)).Stored).IsEqualTo("POINT(1 2)");
        await Assert.That(SqliteColumnTypes.Default.With(new PostgresSpotColumn()).Declare(typeof(Spot))).IsEqualTo("geography");
    }

    [Test]
    public async Task A_StoredBy_that_names_no_column_type_is_refused()
    {
        await Assert.That(() => new StoredByAttribute(typeof(string))).Throws<ArgumentException>();
        await Assert.That(() => SqliteColumnTypes.Default.Declare(typeof(Unmakeable))).Throws<ArgumentException>().WithMessageContaining("parameterless constructor");
    }

    [StoredBy(typeof(NeedsArgument))]
    private sealed record Unmakeable(int Value);

    private sealed class NeedsArgument(string declared) : ColumnType
    {
        public override string Declared => declared;

        public override bool Stores(Type type) => false;

        public override StoredValue Store(object value) => StoredValue.Null;
    }

    [Test]
    public async Task Secret_headers_are_left_out_of_what_is_stored_as_JSON()
    {
        var headers = new Dictionary<string, object>
        {
            ["authorization"] = "Bearer abc",
            ["Accept"] = "text/html",
            ["Inner"] = new Dictionary<string, string> { ["Cookie"] = "session=1" },
        };

        var stored = (string)SqliteColumnTypes.Default.Store(headers).Stored;

        await Assert.That(stored).DoesNotContain("abc");
        await Assert.That(stored).DoesNotContain("session=1");
        await Assert.That(stored).Contains("\"authorization\":\"[left out]\"");
        await Assert.That(stored).Contains("\"Accept\":\"text/html\"");
    }

    private sealed record Place(double Latitude, double Longitude);

    // A plugin's own kind of value, stored as a point.
    private sealed class PlaceColumn : ColumnType
    {
        public override string Declared => "POINT";

        public override bool Stores(Type type) => type == typeof(Place);

        public override StoredValue Store(object value)
        {
            var place = (Place)value;
            return new StoredValue(StoredKind.Text, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"({place.Latitude},{place.Longitude})"), IsWhole: false);
        }

        public override object? Read(object stored)
        {
            var parts = ((string)stored).Trim('(', ')').Split(',');
            return new Place(double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    // ---- Helpers ----

    private static string DatabaseFile(TemporaryFolder meep, string name) => Path.Combine(meep.Path, "databases", name + ".sqlite");

    // Two databases in Meep's folder, shop and open, each with a table T of one row that says which it's from.
    private static async Task MakeShopAndOpen(TemporaryFolder meep)
    {
        var made = await TestRun.Start("""
            Interval 1ms count=1
                Insert into T Name="from shop" database="shop"
                Insert into T Name="from open" database="open"
            """, meepFolder: meep.Path);
        await Assert.That(made.Unhandled).IsEmpty();
    }

    private static async Task AssertReachesOnlyItsOwn(TestRun run)
    {
        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.At("Sink")).IsEmpty();
        var error = ((ErrorMessage)run.At("Refusals").Single()).Error;
        await Assert.That(error).Contains("SQL here reaches only one database, so it can't use ATTACH or VACUUM");
        await Assert.That(error).Contains("database= or file=");
    }

    private static SqliteConnection Open(TemporaryFolder meep, string name = "test")
    {
        Directory.CreateDirectory(Path.Combine(meep.Path, "databases"));
        return OpenFile(DatabaseFile(meep, name));
    }

    private static SqliteConnection OpenFile(string file)
    {
        var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        connection.Open();
        return connection;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<(string Name, string Type, long Key)> Columns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name, type, pk FROM pragma_table_info('{table}')";
        using var reader = command.ExecuteReader();
        var columns = new List<(string, string, long)>();
        while (reader.Read())
            columns.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        return columns;
    }
}
