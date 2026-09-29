using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

internal static class EndpointHelpers
{
    // Raised by the schema's plan-limit triggers (enforce_plan_limits).
    private const string PlanLimitReached = "53400";

    /// <summary>
    /// The schema carries real constraints (unique batch numbers, production
    /// type integrity, timeline ordering). Translating them into HTTP responses
    /// makes the database the single validation authority instead of duplicating
    /// every rule in C#.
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
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException postgres)
        {
            return postgres.SqlState switch
            {
                PostgresErrorCodes.UniqueViolation => Results.Problem(
                    title: "Duplicate value",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status409Conflict),
                PostgresErrorCodes.ForeignKeyViolation => Results.Problem(
                    title: "Related record not found",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.CheckViolation => Results.Problem(
                    title: "Constraint violated",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.NotNullViolation => Results.Problem(
                    title: "Missing required value",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.RaiseException => Results.Problem(
                    title: "Business rule violated",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status409Conflict),
                PlanLimitReached => Results.Problem(
                    title: "Plan limit reached",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status402PaymentRequired),
                _ => Results.Problem(
                    title: "Database error",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status500InternalServerError),
            };
        }
    }

    public static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [field] = [message],
        });

    private static string Describe(PostgresException postgres) =>
        string.IsNullOrWhiteSpace(postgres.ConstraintName)
            ? postgres.MessageText
            : $"{postgres.MessageText} (constraint: {postgres.ConstraintName})";
}
