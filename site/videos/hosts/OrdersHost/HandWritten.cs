using Dapper;
using Microsoft.Data.SqlClient;

public record Customer(string Name);
public record Product(string Name, decimal Price);
public record Item(int Quantity, int ProductId) { public Product? Product { get; set; } }
public record Order(int Id, string Status, int CustomerId)
{
    public Customer? Customer { get; set; }
    public List<Item> Items { get; set; } = [];
}

public static class HandWritten
{
    public static async Task<List<Order>> WithCustomers(SqlConnection db)
    {
        var orders = (await db.QueryAsync<Order>(
            "SELECT TOP 100 id, status, customer_id AS CustomerId FROM [dbo].[orders] ORDER BY id")).AsList();

        foreach (var order in orders)
            order.Customer = await db.QuerySingleAsync<Customer>(
                "SELECT name FROM [dbo].[customers] WHERE id = @CustomerId", order);

        return orders;
    }

    public static async Task<List<Order>> WithItems(SqlConnection db)
    {
        var orders = await WithCustomers(db);

        foreach (var order in orders)
        {
            order.Items = (await db.QueryAsync<Item>(
                "SELECT quantity, product_id AS ProductId FROM [dbo].[order_items] WHERE order_id = @Id", order)).AsList();

            foreach (var item in order.Items)
                item.Product = await db.QuerySingleAsync<Product>(
                    "SELECT name, price FROM [dbo].[products] WHERE id = @ProductId", item);
        }

        return orders;
    }
}
