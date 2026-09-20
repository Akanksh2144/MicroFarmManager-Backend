namespace MicroFarmManager.Domain.Common;

public readonly record struct FarmId(Guid Value)
{
    public static FarmId New() => new(Guid.NewGuid());

    public static FarmId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}

public readonly record struct VarietyId(Guid Value)
{
    public static VarietyId New() => new(Guid.NewGuid());

    public static VarietyId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}

public readonly record struct CustomerId(Guid Value)
{
    public static CustomerId New() => new(Guid.NewGuid());

    public static CustomerId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}

public readonly record struct OrderId(Guid Value)
{
    public static OrderId New() => new(Guid.NewGuid());

    public static OrderId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}

public readonly record struct OrderLineId(Guid Value)
{
    public static OrderLineId New() => new(Guid.NewGuid());

    public static OrderLineId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}

public readonly record struct BatchId(Guid Value)
{
    public static BatchId New() => new(Guid.NewGuid());

    public static BatchId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}

public readonly record struct ProductionPlanId(Guid Value)
{
    public static ProductionPlanId New() => new(Guid.NewGuid());

    public static ProductionPlanId From(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}
