using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;

public sealed record OrderLine(int ProductId, int Quantity);

public sealed class PlaceOrder : IBifrostOperation
{
    public string Name => "placeOrder";
    public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
    public string Signature => "(customerId: Int!, region: String!, lines: [OrderLine!]!): Int";
    public string TypeDefinitions => "input OrderLine { productId: Int! quantity: Int! }";

    public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
    {
        var lines = context.GetArgument<List<OrderLine>>("lines")!;
        if (lines.Count == 0 || lines.Any(l => l.Quantity < 1))
            throw new BifrostExecutionError("An order needs at least one line, each with a quantity of 1 or more.");

        var orderId = await context.InsertAsync("orders", new Dictionary<string, object?>
        {
            ["customer_id"] = context.GetArgument<int>("customerId"),
            ["region"] = context.GetArgument<string>("region"),
            ["status"] = "open",
        });

        // Lock every product first, in id order, then read.
        var ordered = lines.OrderBy(l => l.ProductId).ToList();
        foreach (var id in ordered.Select(l => l.ProductId).Distinct())
            await context.LockRowAsync("products", new Dictionary<string, object?> { ["id"] = id });

        foreach (var line in ordered)
        {
            var key = new Dictionary<string, object?> { ["id"] = line.ProductId };
            var product = (await context.QueryAsync("products", key, columns: new[] { "name", "stock" })).Single();
            var stock = Convert.ToInt32(product["stock"]);
            if (stock < line.Quantity)
                throw new BifrostExecutionError($"Not enough stock of {product["name"]}: {stock} left, {line.Quantity} ordered.");

            await context.InsertAsync("order_items", new Dictionary<string, object?>
            {
                ["order_id"] = orderId,
                ["product_id"] = line.ProductId,
                ["quantity"] = line.Quantity,
            });
            var changed = await context.UpdateAsync("products", new Dictionary<string, object?>
            {
                ["id"] = line.ProductId,
                ["stock"] = stock - line.Quantity,
            });
            if (changed == 0)
                throw new BifrostExecutionError($"You can't change the stock of {product["name"]}.");
        }

        return Convert.ToInt32(orderId);
    }
}
