using System.Globalization;
using System.Net;
using BifrostQL.Core.Forms;
using BifrostQL.Core.Model;
using BifrostQL.Core.Views;
using Microsoft.AspNetCore.Antiforgery;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAntiforgery();
builder.Services.AddSingleton<DemoStore>();
var app = builder.Build();

app.UseStaticFiles();

// Metadata configuration for form controls
var metadata = new FormsMetadataConfiguration()
    .ConfigureColumn("Products", "Status", col =>
    {
        col.EnumValues = ["active", "draft", "discontinued"];
        col.EnumDisplayNames = new Dictionary<string, string>
        {
            ["active"] = "Active",
            ["draft"] = "Draft",
            ["discontinued"] = "Discontinued"
        };
    })
    .ConfigureColumn("Products", "Price", col =>
    {
        col.Min = 0;
        col.Max = 999999.99;
        col.Step = 0.01;
        col.Placeholder = "0.00";
    })
    .ConfigureColumn("Products", "Image", col =>
    {
        col.Accept = "image/png,image/jpeg,image/webp";
    })
    .ConfigureColumn("Customers", "Email", col =>
    {
        col.InputType = "email";
        col.Placeholder = "name@company.com";
    })
    .ConfigureColumn("Customers", "Phone", col =>
    {
        col.InputType = "tel";
        col.Pattern = "[0-9]{3}-[0-9]{3}-[0-9]{4}";
        col.Placeholder = "555-123-4567";
    })
    .ConfigureColumn("Customers", "Country", col =>
    {
        col.EnumValues = ["US", "CA", "GB", "DE", "FR", "JP", "AU"];
        col.EnumDisplayNames = new Dictionary<string, string>
        {
            ["US"] = "United States", ["CA"] = "Canada", ["GB"] = "United Kingdom",
            ["DE"] = "Germany", ["FR"] = "France", ["JP"] = "Japan", ["AU"] = "Australia"
        };
    })
    .ConfigureColumn("Orders", "Status", col =>
    {
        col.EnumValues = ["pending", "shipped", "delivered", "cancelled"];
        col.EnumDisplayNames = new Dictionary<string, string>
        {
            ["pending"] = "Pending",
            ["shipped"] = "Shipped",
            ["delivered"] = "Delivered",
            ["cancelled"] = "Cancelled"
        };
    });

// Routes
app.MapGet("/", () => Results.Content(Pages.Index(), "text/html"));

// A form page: the builder's <form>, with the antiforgery token its POST is checked against.
IResult FormPage(HttpContext http, IAntiforgery antiforgery, string title, string table, FormMode mode,
    IReadOnlyDictionary<string, string?>? values = null, IReadOnlyList<ValidationError>? errors = null, int status = 200)
{
    var form = new BifrostFormBuilder(DemoModel.Create(), "/demo", metadata);
    var html = form.GenerateForm(table, mode, values, errors, http.RequestServices.GetRequiredService<DemoStore>().ForeignKeyOptions(table));
    var tokens = antiforgery.GetAndStoreTokens(http);
    html = html.Replace("</form>",
        $"<input name=\"{tokens.FormFieldName}\" type=\"hidden\" value=\"{WebUtility.HtmlEncode(tokens.RequestToken)}\"></form>");
    return Results.Content(Pages.Wrap(title, html), "text/html", statusCode: status);
}

// The builder's own list and detail pages link to new/ and edit/.
foreach (var path in new[] { "/demo/new/{table}", "/demo/insert/{table}" })
    app.MapGet(path, (string table, DemoStore store, HttpContext http, IAntiforgery antiforgery) =>
        store.Has(table)
            ? FormPage(http, antiforgery, $"New {table}", table, FormMode.Insert)
            : Results.NotFound());

foreach (var path in new[] { "/demo/edit/{table}/{id}", "/demo/update/{table}/{id}" })
    app.MapGet(path, (string table, string id, DemoStore store, HttpContext http, IAntiforgery antiforgery) =>
        store.Record(table, id) is { } values
            ? FormPage(http, antiforgery, $"Edit {table}", table, FormMode.Update, values)
            : Results.NotFound());

app.MapGet("/demo/delete/{table}/{id}", (string table, string id, DemoStore store, HttpContext http, IAntiforgery antiforgery) =>
    store.Record(table, id) is { } values
        ? FormPage(http, antiforgery, $"Delete {table}", table, FormMode.Delete, values)
        : Results.NotFound());

// Where the forms post: check the token, validate, change the in-memory rows, go back to the list.
async Task<IResult> Submit(HttpContext http, IAntiforgery antiforgery, DemoStore store, string table, FormMode mode, string? id)
{
    if (!await antiforgery.IsRequestValidAsync(http))
        return Results.BadRequest("The form has expired. Reload the page and submit it again.");
    if (!store.Has(table) || (id is not null && store.Record(table, id) is null))
        return Results.NotFound();

    var tableModel = DemoModel.Create().GetTableFromDbName(table);
    var form = await http.Request.ReadFormAsync();
    var values = tableModel.Columns
        .Where(c => form.ContainsKey(c.ColumnName))
        .ToDictionary(c => c.ColumnName, c => (string?)form[c.ColumnName].ToString());
    if (id is not null)
        values["Id"] = id;

    var listUrl = $"/demo/list/{tableModel.DbName}";
    if (mode == FormMode.Delete)
    {
        store.Delete(table, id!);
        return Results.Redirect(listUrl);
    }

    var result = new BifrostFormValidator().Validate(values, tableModel, mode, metadata);
    var errors = result.Errors.ToList();
    var row = DemoStore.ToRow(tableModel, values, errors);
    if (errors.Count > 0)
        return FormPage(http, antiforgery, $"{(mode == FormMode.Insert ? "New" : "Edit")} {tableModel.DbName}",
            table, mode, values, errors, status: 400);

    // A browser sends nothing for a file input left alone, so an update keeps the stored file.
    foreach (var file in form.Files)
    {
        using var content = new MemoryStream();
        await file.CopyToAsync(content);
        if (content.Length > 0 && tableModel.ColumnLookup.ContainsKey(file.Name))
            row[file.Name] = content.ToArray();
    }

    if (id is null)
        store.Insert(table, row);
    else
        store.Update(table, id, row);
    return Results.Redirect(listUrl);
}

app.MapPost("/demo/form/{table}/insert", (string table, HttpContext http, IAntiforgery antiforgery, DemoStore store) =>
    Submit(http, antiforgery, store, table, FormMode.Insert, null));
app.MapPost("/demo/form/{table}/update/{id}", (string table, string id, HttpContext http, IAntiforgery antiforgery, DemoStore store) =>
    Submit(http, antiforgery, store, table, FormMode.Update, id));
app.MapPost("/demo/form/{table}/delete/{id}", (string table, string id, HttpContext http, IAntiforgery antiforgery, DemoStore store) =>
    Submit(http, antiforgery, store, table, FormMode.Delete, id));

app.MapGet("/demo/view/{table}/{id}", (string table, string id, DemoStore store) =>
{
    if (store.Record(table, id) is not { } record)
        return Results.NotFound();
    var detail = new DetailViewBuilder(DemoModel.Create(), "/demo");
    var html = detail.GenerateDetailView(table, record.ToDictionary(kv => kv.Key, kv => (object?)kv.Value));
    return Results.Content(Pages.Wrap($"{table} Detail", html), "text/html");
});

app.MapGet("/demo/list/{table}", (string table, int? page, int? size, string? sort, string? dir, string? search, DemoStore store) =>
{
    if (!store.Has(table))
        return Results.NotFound();
    var records = store.Records(table, sort, descending: dir == "desc", search);
    var pagination = new PaginationInfo(page ?? 1, size ?? 10, records.Count);
    var shown = records.Skip((pagination.CurrentPage - 1) * pagination.PageSize).Take(pagination.PageSize).ToList();
    var list = new ListViewBuilder(DemoModel.Create(), "/demo");
    var html = list.GenerateListView(table, shown, pagination, sort, dir, search);
    return Results.Content(Pages.Wrap(table, html), "text/html");
});

app.MapGet("/demo/validation/{table}", (string table, DemoStore store, HttpContext http, IAntiforgery antiforgery) =>
{
    if (!store.Has(table))
        return Results.NotFound();
    var errors = new List<ValidationError>
    {
        new("Name", "Name is required"),
        new("Price", "Price must be a valid number")
    };
    var values = new Dictionary<string, string?> { ["Name"] = "", ["Price"] = "abc" };
    return FormPage(http, antiforgery, "Validation Demo", table, FormMode.Insert, values, errors);
});

app.Run();

// HTML page wrapper
static class Pages
{
    public static string Wrap(string title, string body) => $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>{title} - BifrostQL Forms</title>
          <link rel="stylesheet" href="/bifrost-forms.css">
        </head>
        <body>
          <nav style="max-width:960px;margin:0 auto 2rem;padding:1rem 0;border-bottom:1px solid #ccc">
            <strong>BifrostQL Forms</strong> |
            <a href="/">Home</a> |
            <a href="/demo/list/Products">Products</a> |
            <a href="/demo/list/Customers">Customers</a> |
            <a href="/demo/list/Orders">Orders</a>
          </nav>
          <main>{body}</main>
          <script src="/bifrost-forms-enhance.js" defer></script>
        </body>
        </html>
        """;

    public static string Index() => Wrap("Home", """
        <div style="max-width:600px;margin:0 auto">
          <h1>BifrostQL Forms Sample</h1>
          <p>Demonstrates schema-driven HTML forms with in-memory data.</p>
          <h2>Forms</h2>
          <ul>
            <li><a href="/demo/insert/Products">New Product</a> - file upload, enum, FK dropdown</li>
            <li><a href="/demo/insert/Customers">New Customer</a> - email, phone, country enum</li>
            <li><a href="/demo/insert/Orders">New Order</a> - FK dropdowns, status enum</li>
            <li><a href="/demo/update/Products/1">Edit Product #1</a></li>
            <li><a href="/demo/delete/Products/1">Delete Product #1</a></li>
            <li><a href="/demo/validation/Products">Validation Errors</a></li>
          </ul>
          <h2>Views</h2>
          <ul>
            <li><a href="/demo/list/Products">Products</a></li>
            <li><a href="/demo/list/Customers">Customers</a></li>
            <li><a href="/demo/view/Products/1">Product Detail</a></li>
            <li><a href="/demo/view/Customers/1">Customer Detail</a></li>
          </ul>
        </div>
        """);
}

// In-memory demo model (avoids test-project dependency)
static class DemoModel
{
    public static IDbModel Create()
    {
        var categories = MakeTable("Categories",
            Col("Id", "int", pk: true, identity: true),
            Col("Name", "nvarchar"),
            Col("Description", "nvarchar", nullable: true));

        var products = MakeTable("Products",
            Col("Id", "int", pk: true, identity: true),
            Col("Name", "nvarchar"),
            Col("Description", "ntext", nullable: true),
            Col("Price", "decimal"),
            Col("CategoryId", "int"),
            Col("Image", "varbinary", nullable: true),
            Col("InStock", "bit"),
            Col("Status", "nvarchar"));

        var customers = MakeTable("Customers",
            Col("Id", "int", pk: true, identity: true),
            Col("Name", "nvarchar"),
            Col("Email", "nvarchar"),
            Col("Phone", "nvarchar", nullable: true),
            Col("Country", "nvarchar"));

        var orders = MakeTable("Orders",
            Col("Id", "int", pk: true, identity: true),
            Col("CustomerId", "int"),
            Col("ProductId", "int"),
            Col("Quantity", "int"),
            Col("TotalPrice", "decimal"),
            Col("Status", "nvarchar"));

        // Single links (FK relationships)
        AddSingleLink(products, "CategoryId", categories, "Id", "Categories");
        AddSingleLink(orders, "CustomerId", customers, "Id", "Customers");
        AddSingleLink(orders, "ProductId", products, "Id", "Products");

        return new SimpleDbModel(categories, products, customers, orders);
    }

    private static ColumnDto Col(string name, string type, bool pk = false, bool identity = false, bool nullable = false) =>
        new() { ColumnName = name, GraphQlName = name, NormalizedName = name, DataType = type, IsPrimaryKey = pk, IsIdentity = identity, IsNullable = nullable };

    private static DbTable MakeTable(string name, params ColumnDto[] columns)
    {
        var lookup = columns.ToDictionary(c => c.ColumnName, c => c, StringComparer.OrdinalIgnoreCase);
        return new DbTable
        {
            DbName = name,
            GraphQlName = name,
            NormalizedName = name,
            TableSchema = "dbo",
            ColumnLookup = lookup,
            GraphQlLookup = lookup,
        };
    }

    private static void AddSingleLink(DbTable child, string childCol, DbTable parent, string parentCol, string linkName)
    {
        child.SingleLinks[linkName] = new TableLinkDto
        {
            Name = $"{child.DbName}->{parent.DbName}",
            ChildTable = child,
            ChildId = child.ColumnLookup[childCol],
            ParentTable = parent,
            ParentId = parent.ColumnLookup[parentCol],
        };
    }

}

// The sample's rows, held in memory: they reset when the sample restarts. One lock covers every
// table; rows are copied in and out so no request sees another's half-written row.
sealed class DemoStore
{
    private readonly object _gate = new();

    private readonly Dictionary<string, List<Dictionary<string, object?>>> _tables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Categories"] =
        [
            D("Id", 1, "Name", "Electronics"),
            D("Id", 2, "Name", "Books"),
            D("Id", 3, "Name", "Clothing"),
        ],
        ["Products"] =
        [
            D("Id", 1, "Name", "Wireless Mouse", "Description", "Ergonomic wireless mouse", "Price", 29.99m, "CategoryId", 1, "InStock", true, "Status", "active"),
            D("Id", 2, "Name", "USB-C Hub", "Price", 49.99m, "CategoryId", 1, "InStock", true, "Status", "active"),
            D("Id", 3, "Name", "Design Patterns", "Price", 39.95m, "CategoryId", 2, "InStock", true, "Status", "active"),
            D("Id", 4, "Name", "Cotton T-Shirt", "Price", 24.99m, "CategoryId", 3, "InStock", true, "Status", "active"),
        ],
        ["Customers"] =
        [
            D("Id", 1, "Name", "Alice Johnson", "Email", "alice@example.com", "Phone", "555-100-2000", "Country", "US"),
            D("Id", 2, "Name", "Bob Smith", "Email", "bob@example.com", "Phone", "555-200-3000", "Country", "CA"),
            D("Id", 3, "Name", "Carol White", "Email", "carol@example.com", "Phone", null, "Country", "GB"),
        ],
        ["Orders"] =
        [
            D("Id", 1, "CustomerId", 1, "ProductId", 1, "Quantity", 2, "TotalPrice", 59.98m, "Status", "shipped"),
            D("Id", 2, "CustomerId", 1, "ProductId", 3, "Quantity", 1, "TotalPrice", 39.95m, "Status", "delivered"),
            D("Id", 3, "CustomerId", 2, "ProductId", 2, "Quantity", 1, "TotalPrice", 49.99m, "Status", "pending"),
        ],
    };

    public bool Has(string table) => _tables.ContainsKey(table);

    /// <summary>The row as the form and detail builders take it, or null when there is none.</summary>
    public Dictionary<string, string?>? Record(string table, string id)
    {
        lock (_gate)
            return Find(table, id)?.ToDictionary(kv => kv.Key, kv => Text(kv.Value));
    }

    public List<IReadOnlyDictionary<string, object?>> Records(string table, string? sort, bool descending, string? search)
    {
        lock (_gate)
        {
            IEnumerable<Dictionary<string, object?>> rows = _tables[table];
            if (!string.IsNullOrWhiteSpace(search))
                rows = rows.Where(r => r.Values.Any(v => Text(v)?.Contains(search, StringComparison.OrdinalIgnoreCase) == true));
            if (!string.IsNullOrEmpty(sort))
            {
                object? Key(Dictionary<string, object?> r) => r.GetValueOrDefault(sort);
                rows = descending ? rows.OrderByDescending(Key, Comparer<object?>.Default) : rows.OrderBy(Key, Comparer<object?>.Default);
            }
            return rows.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(r)).ToList();
        }
    }

    public Dictionary<string, IReadOnlyList<(string, string)>> ForeignKeyOptions(string table)
    {
        IReadOnlyList<(string, string)> Options(string parent)
        {
            lock (_gate)
                return _tables[parent].Select(r => (Text(r["Id"])!, Text(r["Name"])!)).ToList();
        }

        return DemoModel.Create().GetTableFromDbName(table).SingleLinks.Values
            .ToDictionary(link => link.ChildId.ColumnName, link => Options(link.ParentTable.DbName));
    }

    public void Insert(string table, Dictionary<string, object?> row)
    {
        lock (_gate)
        {
            row["Id"] = _tables[table].Select(r => (int)r["Id"]!).DefaultIfEmpty().Max() + 1;
            _tables[table].Add(row);
        }
    }

    public void Update(string table, string id, Dictionary<string, object?> changes)
    {
        lock (_gate)
        {
            if (Find(table, id) is not { } row)
                return;
            foreach (var (column, value) in changes)
                row[column] = value;
        }
    }

    public void Delete(string table, string id)
    {
        lock (_gate)
        {
            if (Find(table, id) is { } row)
                _tables[table].Remove(row);
        }
    }

    // Posted text as column values. A browser sends nothing for a cleared checkbox, and an
    // empty string for a field left blank.
    public static Dictionary<string, object?> ToRow(
        IDbTable table, IReadOnlyDictionary<string, string?> values, List<ValidationError> errors)
    {
        var row = new Dictionary<string, object?>();
        foreach (var column in table.Columns.Where(c => !c.IsPrimaryKey && c.DataType != "varbinary"))
        {
            var text = values.GetValueOrDefault(column.ColumnName);
            if (column.DataType == "bit")
                row[column.ColumnName] = text is "true" or "on" or "1" or "yes";
            else if (string.IsNullOrEmpty(text))
                row[column.ColumnName] = null;
            else if (column.DataType == "int")
            {
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    row[column.ColumnName] = number;
                else
                    errors.Add(new ValidationError(column.ColumnName, $"{column.ColumnName} must be a whole number"));
            }
            else if (column.DataType == "decimal")
            {
                if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                    row[column.ColumnName] = number;
            }
            else
                row[column.ColumnName] = text;
        }
        return row;
    }

    private Dictionary<string, object?>? Find(string table, string id) =>
        _tables.TryGetValue(table, out var rows) ? rows.Find(r => Text(r["Id"]) == id) : null;

    private static string? Text(object? value) => value switch
    {
        null => null,
        bool flag => flag ? "true" : "false",
        byte[] bytes => $"{bytes.Length} bytes",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private static Dictionary<string, object?> D(params object?[] pairs)
    {
        var dict = new Dictionary<string, object?>();
        for (var i = 0; i < pairs.Length; i += 2) dict[(string)pairs[i]!] = pairs[i + 1];
        return dict;
    }
}

sealed class SimpleDbModel : IDbModel
{
    private readonly Dictionary<string, IDbTable> _tables;

    public SimpleDbModel(params IDbTable[] tables)
    {
        _tables = tables.ToDictionary(t => t.DbName, t => t, StringComparer.OrdinalIgnoreCase);
        Tables = tables;
    }

    public IReadOnlyCollection<IDbTable> Tables { get; }
    public IDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();
    public string? GetMetadataValue(string property) => Metadata.TryGetValue(property, out var v) ? v?.ToString() : null;
    public bool GetMetadataBool(string property, bool defaultValue) => Metadata.TryGetValue(property, out var v) && v?.ToString() == "true";
    public IDbTable GetTableByFullGraphQlName(string name) => _tables.Values.First(t => t.GraphQlName == name);
    public IDbTable GetTableFromDbName(string name) => _tables[name];
    public IDbTable GetTableFromDbName(string schema, string dbName)
        => _tables[dbName] is var table && string.Equals(table.TableSchema, schema, StringComparison.OrdinalIgnoreCase)
            ? table
            : throw new KeyNotFoundException($"No table '{schema}.{dbName}' in the sample model.");
}

/// <summary>Public so the sample's tests can host it.</summary>
public partial class Program;
