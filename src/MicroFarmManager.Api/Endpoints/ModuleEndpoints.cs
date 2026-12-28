using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The modules of the caller's brand. Any member may read them; changing one needs
/// organization:manage. Switching a module off hides it and refuses its routes, and
/// keeps every record.
/// </summary>
public static class ModuleEndpoints
{
    public sealed record ModuleResponse(string Code, string Name, string Description, bool Enabled);

    /// <param name="Enabled">Required, so an empty body can't switch a module off by accident.</param>
    public sealed record UpdateModuleRequest(bool? Enabled);

    public static IEndpointRouteBuilder MapModuleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/organization/modules").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", ListAsync)
            .WithName("ListModules")
            .Produces<List<ModuleResponse>>(StatusCodes.Status200OK);

        group.MapPut("/{code}", UpdateAsync)
            .WithName("UpdateModule")
            .RequirePermission("organization:manage")
            .Produces<ModuleResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> ListAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select m.code, m.name, m.description,
                   m.code in (select private.organization_module_codes(@org))
            from public.modules m
            order by m.sort_order, m.code
            """);
        command.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, tenant.FarmId.Value);

        var modules = new List<ModuleResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            modules.Add(Read(reader));
        }

        return Results.Ok(modules);
    }

    private static async Task<IResult> UpdateAsync(
        string code,
        [FromBody] UpdateModuleRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.Enabled is not { } enabled)
        {
            return EndpointHelpers.Invalid("enabled", "Say whether the module is on or off.");
        }

        // An unknown code selects no row, so nothing is written and nothing comes back.
        await using var command = dataSource.CreateCommand("""
            with saved as (
                insert into public.organization_modules (organization_id, module_code, is_enabled, updated_by_user_id)
                select @org, m.code, @enabled, @user
                from public.modules m
                where m.code = @code
                on conflict (organization_id, module_code) do update
                    set is_enabled = excluded.is_enabled,
                        updated_by_user_id = excluded.updated_by_user_id
                returning module_code, is_enabled
            )
            select m.code, m.name, m.description, saved.is_enabled
            from saved
            join public.modules m on m.code = saved.module_code
            """);
        command.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        command.Parameters.AddWithValue("code", NpgsqlDbType.Text, code);
        command.Parameters.AddWithValue("enabled", NpgsqlDbType.Boolean, enabled);
        command.Parameters.Add(new NpgsqlParameter<Guid?>("user", NpgsqlDbType.Uuid) { TypedValue = caller.UserId });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Results.Ok(Read(reader))
            : Results.Problem(
                title: "Module not found",
                detail: "There is no module with that code.",
                statusCode: StatusCodes.Status404NotFound);
    }

    private static ModuleResponse Read(NpgsqlDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3));
}
