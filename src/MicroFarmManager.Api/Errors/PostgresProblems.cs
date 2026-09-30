using Npgsql;

namespace MicroFarmManager.Api.Errors;

/// <summary>
/// Turns PostgreSQL errors caused by the request (constraint violations, bad
/// values, trigger rules, plan limits, lock conflicts) into 4xx problems.
/// Anything else is a server fault and stays an exception, so it is logged,
/// reported and answered with a generic 500 that names no tables or columns.
/// </summary>
internal static class PostgresProblems
{
    // Raised by the schema's plan-limit triggers (enforce_plan_limits).
    private const string PlanLimitReached = "53400";

    public static bool TryMap(PostgresException postgres, out IResult result)
    {
        result = postgres.SqlState switch
        {
            PostgresErrorCodes.UniqueViolation => Problem("Duplicate value", postgres, StatusCodes.Status409Conflict),
            PostgresErrorCodes.ForeignKeyViolation => Problem("Related record not found", postgres, StatusCodes.Status400BadRequest),
            PostgresErrorCodes.CheckViolation => Problem("Constraint violated", postgres, StatusCodes.Status400BadRequest),
            PostgresErrorCodes.NotNullViolation => Problem("Missing required value", postgres, StatusCodes.Status400BadRequest),
            PostgresErrorCodes.StringDataRightTruncation => Problem("Value too long", postgres, StatusCodes.Status400BadRequest),
            PostgresErrorCodes.NumericValueOutOfRange => Problem("Number out of range", postgres, StatusCodes.Status400BadRequest),
            PostgresErrorCodes.InvalidTextRepresentation => Problem("Invalid value", postgres, StatusCodes.Status400BadRequest),
            PostgresErrorCodes.InvalidDatetimeFormat or PostgresErrorCodes.DatetimeFieldOverflow =>
                Problem("Invalid date", postgres, StatusCodes.Status400BadRequest),
            // Schema functions raise 'Unauthorized...' from their auth.uid() permission checks.
            PostgresErrorCodes.RaiseException when postgres.MessageText.StartsWith("Unauthorized", StringComparison.Ordinal) =>
                Results.Problem(
                    title: "Permission denied",
                    detail: "You do not have permission to perform this action.",
                    statusCode: StatusCodes.Status403Forbidden),
            PostgresErrorCodes.RaiseException => Problem("Business rule violated", postgres, StatusCodes.Status409Conflict),
            PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable =>
                Results.Problem(
                    title: "Busy, please retry",
                    detail: "Someone else was changing the same records. Nothing was saved; try again.",
                    statusCode: StatusCodes.Status409Conflict),
            PlanLimitReached => Problem("Plan limit reached", postgres, StatusCodes.Status402PaymentRequired),
            _ => null!,
        };

        return result is not null;
    }

    public static IResult Concurrency() => Results.Problem(
        title: "Changed by someone else",
        detail: "This record changed while you were editing it. Nothing was saved; refresh and try again.",
        statusCode: StatusCodes.Status409Conflict);

    private static IResult Problem(string title, PostgresException postgres, int statusCode) =>
        Results.Problem(title: title, detail: Describe(postgres), statusCode: statusCode);

    private static string Describe(PostgresException postgres) =>
        string.IsNullOrWhiteSpace(postgres.ConstraintName)
            ? postgres.MessageText
            : $"{postgres.MessageText} (constraint: {postgres.ConstraintName})";
}
