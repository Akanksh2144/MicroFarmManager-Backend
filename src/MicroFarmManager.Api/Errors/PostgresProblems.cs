using System.Diagnostics;
using Npgsql;

namespace MicroFarmManager.Api.Errors;

/// <summary>
/// Turns PostgreSQL errors caused by the request (constraint violations, bad
/// values, trigger rules, plan limits, lock conflicts) into 4xx problems.
/// Anything else is a server fault and stays an exception, so it is logged,
/// reported and answered with a generic 500 that names no tables or columns.
/// Only messages authored in our own functions (RAISE EXCEPTION) reach the
/// client; constraint, table and column names stay in the logs.
/// </summary>
internal static class PostgresProblems
{
    // Raised by the schema's plan-limit triggers (enforce_plan_limits).
    private const string PlanLimitReached = "53400";

    // Raised by the stock functions, with a message written for people.
    private const string StockRulePrefix = "ST";

    // Raised by the refund functions, the same way.
    private const string RefundRulePrefix = "RF";

    // Raised when a loose product is used where only packs fit, the same way.
    private const string ProductRulePrefix = "PR";

    /// <summary>Nothing is wrong with the request, so sending it again is right.</summary>
    public const string Busy = "busy";

    public const int MaxAuthoredMessageLength = 300;

    public const string ForeignKeyMessage = "Referenced record not found or belongs to another organization.";

    public const string CheckMessage = "Value is not allowed.";

    public const string DuplicateMessage = "A record with the same value already exists.";

    private static readonly Dictionary<string, string> UniqueMessages = new(StringComparer.Ordinal)
    {
        ["uq_organizations_order_code"] = "Another farm already uses this code. Pick a different one.",
        ["uq_products_org_sku"] = "A product with this SKU already exists.",
        ["uq_products_org_name"] = "A product with this name already exists.",
        ["uq_products_org_name_weight"] = "A product with this name and weight already exists.",
        ["uq_products_group_options"] = "This product already has that size. Change the size or edit the one it has.",
        ["uq_products_org_barcode"] = "Another product already has this barcode.",
        ["uq_product_groups_org_name"] = "A product with this name already exists.",
        ["uq_crops_org_sku"] = "A crop with this SKU already exists.",
        ["uq_crops_org_name"] = "A crop with this name already exists.",
        ["uq_consumables_org_sku"] = "A consumable with this SKU already exists.",
        ["uq_consumables_org_name"] = "A consumable with this name already exists.",
        ["uq_customers_org_account"] = "A customer with this account number already exists.",
        ["uq_suppliers_org_code"] = "A supplier with this code already exists.",
        ["uq_suppliers_org_name"] = "A supplier with this name already exists.",
        ["uq_facilities_org_code"] = "A facility with this code already exists.",
        ["uq_facility_zones_facility_code"] = "A zone with this code already exists in this facility.",
        ["uq_racks_zone_code"] = "A rack with this code already exists in this zone.",
        ["uq_shelves_rack_code"] = "A shelf with this code already exists on this rack.",
        ["uq_shelves_rack_tier"] = "This rack already has a shelf at that tier.",
        ["uq_inv_locations_facility_code"] = "A location with this code already exists in this facility.",
        ["uq_batches_org_batch_number"] = "A batch with this number already exists.",
        ["uq_batch_trays_batch_tray_number"] = "This batch already has a tray with that number.",
        ["uq_batch_trays_org_barcode"] = "A tray with this barcode already exists.",
        ["uq_harvest_logs_org_lot"] = "A harvest with this lot number already exists.",
        ["uq_harvest_log_trays_tray"] = "This tray has already been harvested.",
        ["uq_pkg_stock_org_lot"] = "Packaged stock with this lot number already exists.",
        ["uq_seed_lots_org_supplier_lot"] = "This supplier lot number is already recorded.",
        ["uq_seed_lots_org_supplier_lot_ci"] = "This supplier lot number is already recorded.",
        ["uq_seed_lots_org_internal_code"] = "A seed lot with this internal code already exists.",
        ["uq_sales_orders_org_number"] = "An order with this number already exists.",
        ["uq_invoices_org_number"] = "An invoice with this number already exists.",
        ["uq_credit_notes_org_number"] = "A credit note with this number already exists.",
        ["uq_payments_org_number"] = "A payment with this number already exists.",
        ["uq_tasks_org_task_number"] = "A task with this number already exists.",
        ["uq_task_templates_org_code"] = "A task template with this code already exists.",
        ["uq_recipe_items_prod_crop"] = "This crop is already part of the blend.",
        ["uq_crop_seed_mix_crop_component"] = "This crop is already part of the seed mix.",
        ["uq_roles_org_code"] = "A role with this code already exists.",
        ["uq_org_memberships_org_email"] = "This person is already a member of the organization.",
        ["uq_organization_invites_pending_email"] = "A pending invitation already exists for this email.",
        ["uq_membership_roles_member_role"] = "This member already has that role.",
        ["uq_facility_access_member_facility"] = "This member already has access to that facility.",
        ["uq_order_alloc_line_stock"] = "This stock is already allocated to the order line.",
    };

    private static readonly Dictionary<string, string> CheckMessages = new(StringComparer.Ordinal)
    {
        ["chk_products_mrp"] = "The price can't be above the MRP.",
        ["chk_products_sale_price"] = "The offer price has to be below the price.",
        ["chk_products_sale_window"] = "The offer ends before it starts.",
    };

    /// <param name="logger">Receives the raw database detail, which is never returned to the client.</param>
    public static bool TryMap(PostgresException postgres, out IResult result, ILogger? logger = null)
    {
        result = postgres.SqlState switch
        {
            PostgresErrorCodes.UniqueViolation => Problem("Duplicate value", DescribeUnique(postgres.ConstraintName), StatusCodes.Status409Conflict),
            PostgresErrorCodes.ForeignKeyViolation => Problem("Related record not found", ForeignKeyMessage, StatusCodes.Status400BadRequest),
            PostgresErrorCodes.CheckViolation => Problem("Constraint violated", CheckMessages.GetValueOrDefault(postgres.ConstraintName ?? string.Empty, CheckMessage), StatusCodes.Status400BadRequest),
            PostgresErrorCodes.NotNullViolation => Problem("Missing required value", "A required value is missing.", StatusCodes.Status400BadRequest),
            PostgresErrorCodes.StringDataRightTruncation => Problem("Value too long", "A value is longer than allowed.", StatusCodes.Status400BadRequest),
            PostgresErrorCodes.NumericValueOutOfRange => Problem("Number out of range", "A number is outside the allowed range.", StatusCodes.Status400BadRequest),
            PostgresErrorCodes.InvalidTextRepresentation => Problem("Invalid value", "A value has an invalid format.", StatusCodes.Status400BadRequest),
            PostgresErrorCodes.InvalidDatetimeFormat or PostgresErrorCodes.DatetimeFieldOverflow =>
                Problem("Invalid date", "A date or time value is invalid.", StatusCodes.Status400BadRequest),
            // Schema functions raise 'Unauthorized...' from their auth.uid() permission checks.
            PostgresErrorCodes.RaiseException when postgres.MessageText.StartsWith("Unauthorized", StringComparison.Ordinal) =>
                Results.Problem(
                    title: "Permission denied",
                    detail: "You do not have permission to perform this action.",
                    statusCode: StatusCodes.Status403Forbidden),
            PostgresErrorCodes.RaiseException => Problem("Business rule violated", AuthoredMessage(postgres.MessageText), StatusCodes.Status409Conflict),
            PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable =>
                Results.Problem(
                    title: "Busy, please retry",
                    detail: "Someone else was changing the same records. Nothing was saved; try again.",
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["code"] = Busy }),
            var state when state.StartsWith(StockRulePrefix, StringComparison.Ordinal)
                || state.StartsWith(RefundRulePrefix, StringComparison.Ordinal)
                || state.StartsWith(ProductRulePrefix, StringComparison.Ordinal) =>
                Results.Problem(
                    title: "Not saved",
                    detail: AuthoredMessage(postgres.MessageText),
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["code"] = RuleCode(state) }),
            PlanLimitReached => Problem("Plan limit reached", AuthoredMessage(postgres.MessageText), StatusCodes.Status402PaymentRequired),
            _ => null!,
        };

        if (result is not null)
        {
            LogRejected(logger, postgres);
        }

        return result is not null;
    }

    private static string RuleCode(string sqlState) => sqlState switch
    {
        "ST001" => "already_undone",
        "ST002" => "already_sold",
        "ST003" => "not_that_many",
        "ST004" => "not_counted",
        "ST006" => "counts_stock",
        "ST007" => "shared_with_shopify",
        "ST008" => "restock_ended",
        "PR001" => "product_was_used",
        "PR002" => "sold_loose",
        "RF001" => "refund_too_much",
        "RF002" => "past_best_before",
        "RF003" => "refund_not_possible",
        "RF004" => "already_gone_back",
        "RF005" => "refund_stays",
        _ => "cannot_undo",
    };

    public static IResult Concurrency() => Results.Problem(
        title: "Changed by someone else",
        detail: "This record changed while you were editing it. Nothing was saved; refresh and try again.",
        statusCode: StatusCodes.Status409Conflict);

    /// <summary>A friendly message for a unique violation that never names the constraint.</summary>
    public static string DescribeUnique(string? constraintName)
    {
        if (string.IsNullOrEmpty(constraintName))
        {
            return DuplicateMessage;
        }

        if (UniqueMessages.TryGetValue(constraintName, out var message))
        {
            return message;
        }

        return constraintName switch
        {
            _ when constraintName.EndsWith("_sku", StringComparison.Ordinal) => "This SKU is already in use.",
            _ when constraintName.EndsWith("_code", StringComparison.Ordinal) => "This code is already in use.",
            _ when constraintName.EndsWith("_name", StringComparison.Ordinal) => "This name is already in use.",
            _ when constraintName.EndsWith("_number", StringComparison.Ordinal) => "This number is already in use.",
            _ when constraintName.EndsWith("_email", StringComparison.Ordinal) => "This email is already in use.",
            _ => DuplicateMessage,
        };
    }

    /// <summary>
    /// A RAISE EXCEPTION message from our own functions: first line only, capped,
    /// so an accidental multi-line or oversized message never dumps internals.
    /// </summary>
    public static string AuthoredMessage(string? messageText)
    {
        var text = messageText ?? string.Empty;
        var newline = text.IndexOfAny(['\r', '\n']);
        if (newline >= 0)
        {
            text = text[..newline];
        }

        text = text.Trim();
        if (text.Length > MaxAuthoredMessageLength)
        {
            text = text[..MaxAuthoredMessageLength].TrimEnd() + "…";
        }

        return text.Length == 0 ? "The request violates a business rule." : text;
    }

    public static void LogRejected(ILogger? logger, PostgresException postgres) =>
        logger?.LogWarning(
            "Database rejected request with {SqlState} (constraint {Constraint}, table {Table}): {Message}. Trace {TraceId}.",
            postgres.SqlState,
            postgres.ConstraintName,
            postgres.TableName,
            postgres.MessageText,
            Activity.Current?.TraceId.ToString());

    private static IResult Problem(string title, string detail, int statusCode) =>
        Results.Problem(title: title, detail: detail, statusCode: statusCode);
}
