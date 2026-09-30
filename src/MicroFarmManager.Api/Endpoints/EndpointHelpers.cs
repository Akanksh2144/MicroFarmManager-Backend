using MicroFarmManager.Api.Errors;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

internal static class EndpointHelpers
{
    /// <summary>
    /// The schema carries real constraints (unique batch numbers, production
    /// type integrity, timeline ordering). Translating them into HTTP responses
    /// makes the database the single validation authority instead of duplicating
    /// every rule in C#. A concurrent write to a row-versioned record becomes a
    /// 409; server faults propagate to the exception handler.
    /// </summary>
    public static async Task<IResult> SaveAsync(
        DbContext db,
        Func<IResult> onSuccess,
        CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return onSuccess();
        }
        catch (DbUpdateConcurrencyException)
        {
            return PostgresProblems.Concurrency();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException postgres
            && PostgresProblems.TryMap(postgres, out var problem))
        {
            return problem;
        }
    }

    /// <summary>
    /// Saves pending deletes. Returns false when the rows are still referenced
    /// (a restricting foreign key, or a trigger such as the blend-total check),
    /// leaving the context empty so the caller can archive instead.
    /// </summary>
    public static async Task<bool> TryDeleteAsync(DbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RaiseException,
        })
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>The organization's IANA time zone; null or unknown zones read as UTC in FarmClock.</summary>
    public static Task<string?> FarmTimeZoneAsync(MicroFarmDbContext db, CancellationToken cancellationToken) =>
        db.Organizations
            .AsNoTracking()
            .Select(o => (string?)o.Timezone)
            .FirstOrDefaultAsync(cancellationToken);

    public static IResult InUse(string detail) => Results.Problem(
        title: "Record in use",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict);

    public static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [field] = [message],
        });
}
