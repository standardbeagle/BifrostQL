---
title: "Database Forms, Subforms, and HTML Form Builders"
description: "Run interactive single-record forms with composite-key subforms in BifrostQL, or render no-JS HTML CRUD forms with BifrostFormBuilder in C#."
---

BifrostQL provides two form stacks over the same `DbModel`: an interactive workbench form builder and runner for single-record data entry, and server-side C# builders that render HTML without JavaScript.

| Stack | Runs in | Persistence | Composite primary keys | Subforms | Use when |
|---|---|---|---|---|---|
| Workbench form builder & runner | Desktop workbench (`FormBuilderPane`) / SPA (`FormRunner`) | [Saved objects](/BifrostQL/concepts/saved-objects/) (`/_saved-objects`, `type: form`) | Supported (full key fetched, updated, and deleted) | Foreign-key child grids and stacked cards | You want interactive data entry in the desktop app or SPA |
| Server-side HTML builders (`BifrostFormBuilder`, `ListViewBuilder`, `DetailViewBuilder`) | ASP.NET Core server (no JavaScript required) | None (rendered on demand from `IDbModel`) | Supported (every key column is a URL path segment) | Not built in | You want server-rendered CRUD pages in an ASP.NET Core app |

## Workbench form builder and runner

The form runner displays one record at a time from a saved form definition, navigates between records, and creates, edits, and deletes rows through the same mutation hooks and validation the grid uses.

Form definitions are stored in the [saved objects](/BifrostQL/concepts/saved-objects/) store as `type: form`, with saved queries, charts and dashboards, so they follow `bifrostui --vault` and every window on that server sees them. Forms an older build saved in browser `localStorage` (`bifrostql_saved_forms`) are imported into the store when the workbench connects.

### Building and opening a form

The form builder (`FormBuilderPane`) reads schema metadata through the desktop bridge (`get-builder-schema`), which is available in the BifrostQL desktop app or a host started with `--enable-http-bridge`. In a plain browser without that bridge, the pane displays `"The form builder is only available in the BifrostQL desktop app."`

1. Select **Form builder** in the workbench header.
2. Choose a table from the **Table** dropdown. Every column is added in schema order with an inferred control; primary keys start read-only and non-null non-key columns start required.
3. Set the form **Title** and layout **Columns** (`1` to `4`).
4. For each column, toggle **Show**, edit the **Label**, choose a **Control** (`Text`, `Multi-line`, `Number`, `Checkbox`, `Date`, `Date & time`, or `Dropdown`), toggle **Read-only**, and reorder rows with **↑** and **↓**.
5. If child tables reference the selected table by foreign key, choose **Grid** or **Stacked** under **Related records**.
6. Click **Save** to store the form as a saved object (reopen saved forms from the **Saved** dropdown, or remove the open form with **Delete**), then click **Run form** to launch the live record runner.

To verify the form works, confirm the toolbar shows the record position (or `No records. Use “New” to create one.` on an empty table), fields populate from the active row, and clicking **New** followed by **Create** lands on the inserted row by its primary key.

### FormDefinition JSON shape

The builder produces and the runner consumes a `FormDefinition` JSON object targeting one table. Valid `control` values are `text`, `textarea`, `number`, `checkbox`, `date`, `datetime`, and `select`; `columns` is clamped to `1`–`4`; and each subform's `mode` is `grid` or `stacked`.

```json
{
  "table": "dbo.Orders",
  "title": "Orders",
  "columns": 2,
  "fields": [
    {
      "column": "Id",
      "label": "Id",
      "control": "number",
      "readOnly": true,
      "required": false,
      "include": true
    },
    {
      "column": "CustomerName",
      "label": "Customer Name",
      "control": "text",
      "readOnly": false,
      "required": true,
      "include": true
    },
    {
      "column": "Status",
      "label": "Status",
      "control": "select",
      "readOnly": false,
      "required": true,
      "include": true
    }
  ],
  "subforms": [
    {
      "relationship": "dbo.OrderItems:OrderId",
      "childTable": "dbo.OrderItems",
      "parentColumns": ["Id"],
      "childColumns": ["OrderId"],
      "label": "Order Items",
      "mode": "grid"
    }
  ]
}
```

### Running a form

- **Navigation** — first, previous, next, last, and new, plus jump-to by primary key. Paged fetches use the query-builder helpers, so a row with a composite or BigInt key is fetched, updated, and deleted by its full key.
- **CRUD** — create, update, and delete run through the grid's mutation hooks, and delete asks for confirmation in a dialog first. Field validation runs before submit, and server errors attach per-field when the GraphQL error path ends at a displayed column. A new-record insert lands on the created row using the returned identity key or the submitted key values.
- **Widgets** — each field's input is chosen from the saved definition. `FormRunnerHost` also accepts a `fieldMetadata` map of app-metadata hints (`widget`, `readOnly`, and `visible`) that override it. The workbench's **Form builder** loads those hints from the host's [`/_app-metadata`](/BifrostQL/concepts/app-metadata-overlay/) endpoint (the `fields` of the form's `schema.table` entity) when you click **Run form**; a host that serves no overlay, such as the desktop app, runs the form from the saved definition alone.

Forms use the transport the editor is set to, HTTP or binary.

### Subforms (related records)

A form can embed subforms: child grids or stacked cards bound to the parent record through a schema-known foreign-key relationship.

- The child list is filtered by matching the parent key columns to the child foreign-key columns through GraphQL variables.
- The **Add** button (labelled **Add** plus the subform's name) prefills the child foreign-key columns from the parent and hides them from input. **Edit** opens the child row in an inline form runner. **Delete** removes a foreign-key child after a confirmation dialog, and a failed delete shows its error in the subform.
- Navigating the parent refreshes its children.
- A saved form keeps its subforms and each one's grid or stacked mode, so reopening it after a reload shows the same Related records.

#### Composite foreign keys

Subforms support composite foreign keys when both sides expose matching column lists. When a relationship's column lists are incomplete or mismatched, or a parent key value is null, the subform displays `"Related records unavailable: this relationship is incomplete."` and loads no rows.

## Server-side HTML form and view builders

`BifrostQL.Core` ships three server-side builders for pages that run without JavaScript: `BifrostFormBuilder` (`BifrostQL.Core.Forms`), plus `ListViewBuilder` and `DetailViewBuilder` (`BifrostQL.Core.Views`). Each returns HTML-encoded markup generated from `IDbModel`:

- **`BifrostFormBuilder(IDbModel dbModel, string basePath = "/bifrost", FormsMetadataConfiguration? metadataConfiguration = null)`**
  - `string GenerateForm(string tableName, FormMode mode, IReadOnlyDictionary<string, string?>? values = null, IReadOnlyList<ValidationError>? errors = null, IReadOnlyDictionary<string, IReadOnlyList<(string value, string displayText)>>? foreignKeyOptions = null)` (also has an `IDbTable` overload).
  - `FormMode` values are `FormMode.Insert` (excludes identity columns), `FormMode.Update` (pre-populates values and emits primary keys as hidden inputs), and `FormMode.Delete` (renders a read-only `<dl>` summary with hidden key inputs and a confirmation submit button).
  - Emits `<form method="POST" action="{basePath}/form/{table}/{mode}[/{key}]">`, adding `enctype="multipart/form-data"` for non-delete forms when the table has a binary or file-storage column.
- **`BifrostFormValidator`**
  - `ValidationResult Validate(IReadOnlyDictionary<string, string?> formValues, IDbTable table, FormMode mode)`, with overloads that add `FormsMetadataConfiguration? metadataConfig` and then `ITypeMapper? typeMapper`, returns a `ValidationResult` (`IsValid` and `Errors` of `ValidationError(FieldName, Message)`) that you pass back into `GenerateForm` to re-render with per-field errors.
- **`ListViewBuilder(IDbModel dbModel, string basePath = "/bifrost", int maxColumns = 7)`**
  - `string GenerateListView(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> records, PaginationInfo pagination, string? currentSort = null, string? currentDir = null, string? currentSearch = null)` (also has an `IDbTable` overload) emits a search form, a sortable table, and pagination links using `PaginationInfo(currentPage, pageSize, totalRecords)`.
- **`DetailViewBuilder(IDbModel dbModel, string basePath = "/bifrost")`**
  - `string GenerateDetailView(string tableName, IReadOnlyDictionary<string, object?> recordData)` (also has an `IDbTable` overload) emits a `<dl>` field list plus edit, delete, and list action links.

The `{key}` part of `BifrostFormBuilder` form actions, and of the row links `ListViewBuilder` and `DetailViewBuilder` generate (`{basePath}/view|edit|delete/{table}/{key}`), is one path segment per primary-key column in the table's declared key order: a row keyed `(order_id, line_no)` = `(A-1, 2)` is `/edit/order_lines/A-1/2`. The table name and each key value are percent-encoded, so a `/`, `?` or space inside one stays inside its segment (`order lines` is `order%20lines`); decode each segment in your route handler. A row missing any key value gets no row links and a key-less form action.

### Shared schema metadata

Both form stacks read the same `DbModel` and schema metadata. Server-rendered inputs derive their HTML validation attributes from `ValidationRules.ForColumn` — the `min`, `max`, `step`, `minlength`, `maxlength`, `pattern`, `pattern-message`, `input-type`, and `required` metadata keys. A column marked `populate` is dropped from the form entirely. File inputs follow the `file` and `storage` keys.

Above the schema model, the two stacks do not share definitions or storage. The workbench form builder saves `FormDefinition` JSON as a saved object, and the runner reads schema over GraphQL; the C# builders emit finished HTML directly from `IDbModel` and read neither that JSON nor browser storage. Use the server builders for a server-rendered CRUD page in an ASP.NET Core app, and use the form runner in the desktop workbench or SPA.

### Wiring the builders

The builders have no DI registration and no mapped endpoints. Construct them with an `IDbModel` and map the routes yourself:

```csharp
using BifrostQL.Core.Forms;
using BifrostQL.Core.Model;

var forms = new BifrostFormBuilder(model, basePath: "/admin");
var validator = new BifrostFormValidator();

app.UseAuthorization(); // after app.UseBifrostQL(...), before your routes
app.MapGet("/admin/form/{table}/insert", (string table) =>
{
    if (!model.TryGetTableFromDbName(table, out var dbTable))
        return Results.NotFound();

    var html = forms.GenerateForm(dbTable, FormMode.Insert);
    return Results.Content(html, "text/html");
}).RequireAuthorization();

app.MapPost("/admin/form/{table}/insert", async (string table, HttpRequest req) =>
{
    if (!model.TryGetTableFromDbName(table, out var dbTable))
        return Results.NotFound();

    var formData = await req.ReadFormAsync();
    var values = formData.ToDictionary(
        kv => kv.Key,
        kv => (string?)kv.Value.ToString(),
        StringComparer.OrdinalIgnoreCase);

    var result = validator.Validate(values, dbTable, FormMode.Insert);
    if (!result.IsValid)
    {
        var html = forms.GenerateForm(dbTable, FormMode.Insert, values, result.Errors);
        return Results.Content(html, "text/html", statusCode: StatusCodes.Status400BadRequest);
    }

    // Persist the validated values through your write path, then redirect.
    return Results.Redirect($"/admin/list/{Uri.EscapeDataString(dbTable.DbName)}");
}).RequireAuthorization();
```

`BifrostFormBuilder` emits plain `<form method="POST">` markup with no anti-forgery hidden field and registers no authentication or authorization middleware. Because you map the routes yourself, require authorization on every endpoint and add CSRF protection (for example, inject an anti-forgery token from ASP.NET Core's `IAntiforgery` into the rendered form and validate it on POST). Register `builder.Services.AddAuthorization();` before `builder.Build()`, and call `app.UseAuthorization();` after `app.UseBifrostQL(...)` and before your routes. Without both lines, `.RequireAuthorization()` answers 500 or 401 even for a signed-in caller.

`examples/forms-sample/Program.cs` shows minimal-API GET routes for list, view, insert, update, delete, and validation demos returning `Results.Content(html, "text/html")`.

## Related

- [Tabular reports](/BifrostQL/guides/workbench/printable-tables/) — print the records a form maintains.
- [Saved objects](/BifrostQL/concepts/saved-objects/) — how `/_saved-objects` stores user-authored workbench definitions.
- [ER diagram](/BifrostQL/guides/workbench/erd/) — see which foreign-key relationships a subform can bind to.
- [Data workbench overview](/BifrostQL/guides/workbench/)
