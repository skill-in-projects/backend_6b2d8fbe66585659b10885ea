using Backend.Models;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Reads and writes the Dawn Loaf tables. Each day the baker publishes one batch of loaves.
/// </summary>
public class BakeryService
{
    public const int LoavesPerDay = 20;

    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public BakeryService(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Database connection string not found");
        _connectionString = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = "public" }.ToString();
    }

    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    public async Task<List<Loaf>> GetTodayLoavesAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT l.id, l.number, r.id IS NOT NULL AS reserved
            FROM public.dawn_loaves l
            LEFT JOIN public.dawn_reservations r ON r.loaf_id = l.id
            WHERE l.bake_date = @day
            ORDER BY l.number", conn);
        cmd.Parameters.AddWithValue("day", Today);

        var loaves = new List<Loaf>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            loaves.Add(new Loaf(reader.GetInt32(0), reader.GetInt32(1), reader.GetBoolean(2)));
        return loaves;
    }

    public async Task<ReserveOutcome> ReserveAsync(int loafId, string customerName)
    {
        await using var conn = await OpenAsync();

        await using (var check = new NpgsqlCommand(@"
            SELECT COUNT(*) FROM public.dawn_reservations
            WHERE bake_date = @day AND lower(customer_name) = lower(@name)", conn))
        {
            check.Parameters.AddWithValue("day", Today);
            check.Parameters.AddWithValue("name", customerName);
            if ((long)(await check.ExecuteScalarAsync())! > 0) return ReserveOutcome.AlreadyHasOne;
        }

        try
        {
            await using var insert = new NpgsqlCommand(@"
                INSERT INTO public.dawn_reservations (loaf_id, bake_date, customer_name)
                SELECT id, bake_date, @name FROM public.dawn_loaves
                WHERE id = @loaf AND bake_date = @day", conn);
            insert.Parameters.AddWithValue("loaf", loafId);
            insert.Parameters.AddWithValue("day", Today);
            insert.Parameters.AddWithValue("name", customerName);
            return await insert.ExecuteNonQueryAsync() > 0 ? ReserveOutcome.Reserved : ReserveOutcome.NotFound;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return ReserveOutcome.LoafTaken;
        }
    }

    public async Task<Reservation?> GetReservationAsync(string customerName)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT r.loaf_id, l.number, r.customer_name, r.reserved_at
            FROM public.dawn_reservations r
            JOIN public.dawn_loaves l ON l.id = r.loaf_id
            WHERE r.bake_date = @day AND lower(r.customer_name) = lower(@name)", conn);
        cmd.Parameters.AddWithValue("day", Today);
        cmd.Parameters.AddWithValue("name", customerName);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new Reservation(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetDateTime(3));
    }

    public async Task<bool> CancelAsync(string customerName)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(@"
            DELETE FROM public.dawn_reservations
            WHERE bake_date = @day AND lower(customer_name) = lower(@name)", conn);
        cmd.Parameters.AddWithValue("day", Today);
        cmd.Parameters.AddWithValue("name", customerName);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<List<Reservation>> GetAllTodayReservationsAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT r.loaf_id, l.number, r.customer_name, r.reserved_at
            FROM public.dawn_reservations r
            JOIN public.dawn_loaves l ON l.id = r.loaf_id
            WHERE r.bake_date = @day
            ORDER BY l.number", conn);
        cmd.Parameters.AddWithValue("day", Today);

        var reservations = new List<Reservation>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            reservations.Add(new Reservation(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetDateTime(3)));
        return reservations;
    }

    /// <summary>Puts today's batch online. Returns false when today's loaves already exist.</summary>
    public async Task<bool> PublishTodayAsync()
    {
        await using var conn = await OpenAsync();

        await using (var check = new NpgsqlCommand("SELECT COUNT(*) FROM public.dawn_loaves WHERE bake_date = @day", conn))
        {
            check.Parameters.AddWithValue("day", Today);
            if ((long)(await check.ExecuteScalarAsync())! > 0) return false;
        }

        await using var insert = new NpgsqlCommand(@"
            INSERT INTO public.dawn_loaves (bake_date, number)
            SELECT @day, n FROM generate_series(1, @count) AS n", conn);
        insert.Parameters.AddWithValue("day", Today);
        insert.Parameters.AddWithValue("count", LoavesPerDay);
        await insert.ExecuteNonQueryAsync();
        return true;
    }

    /// <summary>
    /// Practice race: resets 2 loaves in a separate stock row, then sends all buyers' reserve calls at the same moment.
    /// </summary>
    public async Task<RaceResult> FireTogetherAsync(int buyers, int loaves)
    {
        await using (var conn = await OpenAsync())
        {
            await using (var clear = new NpgsqlCommand("DELETE FROM public.dawn_race_reservations", conn))
                await clear.ExecuteNonQueryAsync();

            await using var stock = new NpgsqlCommand(@"
                INSERT INTO public.dawn_race_stock (id, loaves_left) VALUES (1, @loaves)
                ON CONFLICT (id) DO UPDATE SET loaves_left = EXCLUDED.loaves_left", conn);
            stock.Parameters.AddWithValue("loaves", loaves);
            await stock.ExecuteNonQueryAsync();
        }

        var answers = await Task.WhenAll(Enumerable.Range(1, buyers).Select(async i =>
        {
            var name = $"Buyer {i}";
            return new RaceAnswer(name, await RaceReserveAsync(name));
        }));

        await using var state = await OpenAsync();
        await using var reservationsCmd = new NpgsqlCommand(@"
            SELECT customer_name, reserved_at FROM public.dawn_race_reservations ORDER BY id", state);
        var reservations = new List<RaceReservation>();
        await using (var reader = await reservationsCmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                reservations.Add(new RaceReservation(reader.GetString(0), reader.GetDateTime(1)));

        await using var leftCmd = new NpgsqlCommand("SELECT loaves_left FROM public.dawn_race_stock WHERE id = 1", state);
        var loavesLeft = (int)(await leftCmd.ExecuteScalarAsync())!;

        return new RaceResult(answers.ToList(), reservations, loavesLeft);
    }

    /// <summary>The plain first version: read the loaves left, wait 200 ms (a stand-in for a payment check), then write.</summary>
    private async Task<string> RaceReserveAsync(string customerName)
    {
        await using var conn = await OpenAsync();

        await using var read = new NpgsqlCommand("SELECT loaves_left FROM public.dawn_race_stock WHERE id = 1", conn);
        var loavesLeft = (int)(await read.ExecuteScalarAsync())!;
        if (loavesLeft <= 0) return "Sold out";

        await Task.Delay(200);

        await using (var write = new NpgsqlCommand("UPDATE public.dawn_race_stock SET loaves_left = @left WHERE id = 1", conn))
        {
            write.Parameters.AddWithValue("left", loavesLeft - 1);
            await write.ExecuteNonQueryAsync();
        }

        await using (var insert = new NpgsqlCommand("INSERT INTO public.dawn_race_reservations (customer_name) VALUES (@name)", conn))
        {
            insert.Parameters.AddWithValue("name", customerName);
            await insert.ExecuteNonQueryAsync();
        }

        return "Reserved";
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        await EnsureSchemaAsync(conn);
        return conn;
    }

    private async Task EnsureSchemaAsync(NpgsqlConnection conn)
    {
        if (_schemaReady) return;

        await _schemaLock.WaitAsync();
        try
        {
            if (_schemaReady) return;

            await using var cmd = new NpgsqlCommand(@"
                CREATE TABLE IF NOT EXISTS public.dawn_loaves (
                    id SERIAL PRIMARY KEY,
                    bake_date DATE NOT NULL,
                    number INT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS public.dawn_reservations (
                    id SERIAL PRIMARY KEY,
                    loaf_id INT NOT NULL UNIQUE REFERENCES public.dawn_loaves(id),
                    bake_date DATE NOT NULL,
                    customer_name TEXT NOT NULL,
                    reserved_at TIMESTAMPTZ NOT NULL DEFAULT now()
                );
                CREATE TABLE IF NOT EXISTS public.dawn_race_stock (
                    id INT PRIMARY KEY,
                    loaves_left INT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS public.dawn_race_reservations (
                    id SERIAL PRIMARY KEY,
                    customer_name TEXT NOT NULL,
                    reserved_at TIMESTAMPTZ NOT NULL DEFAULT now()
                );", conn);
            await cmd.ExecuteNonQueryAsync();
            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }
}

public enum ReserveOutcome
{
    Reserved,
    NotFound,
    LoafTaken,
    AlreadyHasOne
}
