using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Workflows;
using BifrostQL.Model;
using GraphQL;
using GraphQL.Execution;
using GraphQL.Types;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using BifrostQL.Core.Auth;

namespace BifrostQL.Server
{
    /// <summary>
    /// Server-side abstraction for running Bifrost queries and mutations from
    /// sidecar workflow endpoints (see the "Workflow Mutations &amp; Audit Trail"
    /// guide). Every call runs through the SAME GraphQL execution pipeline as a
    /// direct <c>/graphql</c> request — <c>tenant-filter</c>,
    /// <c>PolicyFilterTransformer</c>, <c>PolicyMutationTransformer</c>, and the
    /// audit module all still apply. A workflow endpoint composes business logic
    /// on top of the pipeline; it never bypasses it.
    /// </summary>
    public interface IBifrostWorkflowExecutor : ITransactionalWorkflowExecutor;

    /// <summary>
    /// Default <see cref="IBifrostWorkflowExecutor"/>. It builds a GraphQL
    /// document for the requested operation and executes it through
    /// <see cref="BifrostDocumentExecutor"/> — the identical executor the
    /// <see cref="BifrostHttpMiddleware"/> uses — so the operation traverses the
    /// full transformer/module pipeline. No SQL is generated here and no
    /// authorization is reimplemented.
    /// </summary>
    public sealed class BifrostWorkflowExecutor : IBifrostWorkflowExecutor
    {
        private readonly BifrostDocumentExecutor _executor;
        private readonly PathCache<Inputs> _extensionsLoader;
        private readonly IServiceProvider _services;
        private readonly WorkflowCall _call;

        /// <param name="documentExecuter">Runs the GraphQL documents.</param>
        /// <param name="extensionsLoader">The registered GraphQL endpoints.</param>
        /// <param name="services">The services the pipeline runs with.</param>
        /// <param name="endpoint">
        /// The host's <c>Workflows:Endpoint</c>: the path of the endpoint used by a call made outside an
        /// HTTP request, or within a request whose path names no endpoint (a route of the host's own).
        /// A request whose path names an endpoint uses that one. Null selects the only registered
        /// endpoint; a host with several then refuses such a call. Neither this nor the request decides
        /// for a run that a write started, or for a transition's audit row: those run on the endpoint
        /// of the write.
        /// </param>
        public BifrostWorkflowExecutor(
            IDocumentExecuter documentExecuter,
            PathCache<Inputs> extensionsLoader,
            IServiceProvider services,
            string? endpoint = null)
        {
            _call = new WorkflowCall(endpoint);
            _executor = new BifrostDocumentExecutor(
                documentExecuter ?? throw new ArgumentNullException(nameof(documentExecuter)))
            { Workflow = _call };
            _extensionsLoader = extensionsLoader ?? throw new ArgumentNullException(nameof(extensionsLoader));
            _services = services ?? throw new ArgumentNullException(nameof(services));
        }

        public async Task<IDictionary<string, object?>?> QuerySingleAsync(
            string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(table)) throw new ArgumentException("Table name is required.", nameof(table));
            if (id is null) throw new ArgumentNullException(nameof(id));
            if (userContext is null) throw new ArgumentNullException(nameof(userContext));

            var dbTable = await ResolveTableAsync(table);
            // The schema has no field for a hidden column, so naming one would fail the document.
            var columns = dbTable.Columns
                .Where(c => !c.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                .Select(c => c.GraphQlName);
            var query =
                $"query {{ {dbTable.GraphQlName}(_primaryKey: [{ToGraphQlString(id.ToString())}]) " +
                $"{{ data {{ {string.Join(' ', columns)} }} }} }}";

            var result = await ExecuteAsync(query, userContext, cancellationToken);
            var rows = ExtractRows(result, dbTable.GraphQlName);
            return rows.Count == 0 ? null : rows[0];
        }

        public Task InsertAsync(
            string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
            => InsertReturningKeyAsync(table, values, userContext, cancellationToken);

        private async Task<object?> InsertReturningKeyAsync(
            string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
            => userContext is not null && values is not null && PolicyIdentity.IsEngineWrite(userContext)
               && await FindHiddenEngineTableAsync(table, userContext) is var (endpoint, engineTable)
                ? await InsertAsEngineAsync(endpoint, engineTable, values, userContext, cancellationToken)
                : await MutateAsync(table, "insert", values!, userContext!, cancellationToken);

        /// <summary>
        /// The table <paramref name="table"/> names when it is one BifrostQL writes itself and the schema has no
        /// field for, and the endpoint it is on. Null for any other table, which a document reaches.
        /// </summary>
        private async Task<(string? Endpoint, IDbTable Table)?> FindHiddenEngineTableAsync(string table, IDictionary<string, object?> userContext)
        {
            var inputs = await ResolveEndpointAsync();
            var endpoint = inputs.TryGetValue(IntentEndpointResolver.EndpointInputKey, out var path) ? path as string : null;
            if (IntentEndpointResolver.ResolveModel(inputs, userContext, endpoint, nameof(BifrostWorkflowExecutor)).Model is not DbModel model)
                return null;
            var found = ModelTableReference.Find(model, table) ?? ModelTableReference.Find(model.EngineTables.Keys, table);
            return found is not null && model.HiddenTables.Contains(found) && EngineTables.KindOf(model, found) is not null ? (endpoint, found) : null;
        }

        /// <summary>An engine's insert, through the same mutation pipeline as a document's, by the capability that reaches a hidden table.</summary>
        private async Task<object?> InsertAsEngineAsync(
            string? endpoint, IDbTable table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
        {
            try
            {
                var result = await _services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
                {
                    Table = $"{table.TableSchema}.{table.DbName}",
                    Action = MutationIntentAction.Insert,
                    Data = ToFieldMap(values, table),
                    UserContext = userContext,
                    Endpoint = endpoint,
                    HiddenTableAccess = HiddenTableAccess.Granted,
                }, cancellationToken);
                return result.Value;
            }
            catch (BifrostExecutionError ex)
            {
                // The shape every executor error has (ThrowOnErrors).
                throw new InvalidOperationException(ex.Message, ex);
            }
        }

        public async Task<int> UpdateAsync(
            string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(userContext);
            var count = new WorkflowUpdateCount();
            var countedContext = UserContexts.Copy(userContext);
            countedContext[WorkflowUpdateCount.ContextKey] = count;
            var value = await MutateAsync(table, "update", values, countedContext, cancellationToken);
            // A replayed operation id answers what the first run recorded, 0 for no row, and runs no update.
            return count.Rows
                ?? (Convert.ToString(value, CultureInfo.InvariantCulture) is null or "" or "0" ? 0 : 1);
        }

        /// <summary>
        /// Sends only the key and the state column, with a <see cref="WorkflowTransitionGuard"/> in a
        /// copy of the user context: the pipeline adds <c>state = from</c> to the UPDATE's WHERE and
        /// turns zero affected rows into a CONFLICT error.
        /// </summary>
        public async Task TransitionAsync(
            WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(transition);
            ArgumentNullException.ThrowIfNull(userContext);
            if (string.IsNullOrWhiteSpace(transition.Table))
                throw new ArgumentException("Table name is required.", nameof(transition));

            var dbTable = await ResolveTableAsync(transition.Table);
            var keys = dbTable.KeyColumns.ToArray();
            if (keys.Length != 1)
                throw new ArgumentException(
                    $"A workflow transition needs a single-column primary key; '{dbTable.DbName}' has {keys.Length}.",
                    nameof(transition));
            var stateColumn = dbTable.Columns.FirstOrDefault(c =>
                    string.Equals(c.DbName, transition.StateColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException(
                    $"'{transition.StateColumn}' is not a column of '{dbTable.DbName}'.", nameof(transition));

            var guardedContext = UserContexts.Copy(userContext);
            guardedContext[WorkflowTransitionGuard.ContextKey] = new WorkflowTransitionGuard(
                dbTable, keys[0].DbName, transition.Id, stateColumn.DbName, transition.From);
            await MutateAsync(dbTable, "update", new Dictionary<string, object?>
            {
                [keys[0].DbName] = transition.Id,
                [stateColumn.DbName] = transition.To,
            }, guardedContext, cancellationToken);
        }

        /// <summary>
        /// Opens an <see cref="OperationWriteScope"/>, the transaction a server operation runs in, on
        /// the request endpoint's database. Each call then executes its document with the scope in a
        /// copy of the user context, where the generated fields join it.
        /// </summary>
        public async Task<T> RunInTransactionAsync<T>(
            Func<IWorkflowTransaction, Task<T>> work, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            var connFactory = (IDbConnFactory)((await ResolveEndpointAsync())["connFactory"]
                ?? throw new InvalidDataException("connection factory is not configured"));

            ExceptionDispatchInfo? thrown = null;
            try
            {
                return await OperationWriteScope.RunAsync(connFactory, async scope =>
                {
                    var transaction = new WorkflowTransaction(this, scope);
                    try
                    {
                        return await work(transaction);
                    }
                    catch (Exception ex)
                    {
                        thrown = ExceptionDispatchInfo.Capture(ex);
                        throw;
                    }
                    finally
                    {
                        await transaction.EndAsync();
                    }
                }, cancellationToken);
            }
            catch (Exception ex)
            {
                // What the work threw is the caller's own answer. What the scope threw by itself (a
                // swallowed failure, a failed commit) takes the shape every executor error has.
                thrown?.Throw();
                if (ex is BifrostExecutionError)
                    throw new InvalidOperationException(ex.Message, ex);
                throw;
            }
        }

        /// <summary>One transaction's calls: the executor's own, with the scope added to each user context.</summary>
        private sealed class WorkflowTransaction : IWorkflowTransaction
        {
            private readonly BifrostWorkflowExecutor _executor;
            private readonly OperationWriteScope _scope;
            // One connection runs one command at a time.
            private readonly SemaphoreSlim _turn = new(1, 1);
            private bool _ended;

            public WorkflowTransaction(BifrostWorkflowExecutor executor, OperationWriteScope scope)
            {
                _executor = executor;
                _scope = scope;
            }

            public Task<IDictionary<string, object?>?> QuerySingleAsync(
                string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
                => RunAsync(userContext, context => _executor.QuerySingleAsync(table, id, context, cancellationToken), cancellationToken);

            public Task<object?> InsertAsync(
                string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
                => WriteAsync(userContext, context => _executor.InsertReturningKeyAsync(table, values, context, cancellationToken), cancellationToken);

            Task IWorkflowDataExecutor.InsertAsync(
                string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
                => InsertAsync(table, values, userContext, cancellationToken);

            public Task<int> UpdateAsync(
                string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
                => WriteAsync(userContext, context => _executor.UpdateAsync(table, values, context, cancellationToken), cancellationToken);

            public async Task<int> DeleteAsync(
                string table, object key, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
                => Convert.ToInt32(
                    await WriteAsync(userContext, context => _executor.MutateAsync(table, "delete", key, context, cancellationToken), cancellationToken),
                    CultureInfo.InvariantCulture);

            public Task TransitionAsync(
                WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default)
                => WriteAsync(userContext, async context =>
                {
                    await _executor.TransitionAsync(transition, context, cancellationToken);
                    return true;
                }, cancellationToken);

            /// <summary>Waits for a call in flight and refuses every later one, before the transaction commits.</summary>
            public async Task EndAsync()
            {
                await _turn.WaitAsync();
                _ended = true;
                _turn.Release();
            }

            /// <summary>
            /// Runs a write. Whatever stops it stops the transaction: a refusal raised before any
            /// statement ran (an unknown column, an invalid document) is a failed step too, and a
            /// caller who catches it must not commit the steps around it.
            /// </summary>
            private Task<T> WriteAsync<T>(
                IDictionary<string, object?> userContext, Func<IDictionary<string, object?>, Task<T>> write, CancellationToken cancellationToken)
                => RunAsync(userContext, async context =>
                {
                    try
                    {
                        return await write(context);
                    }
                    catch (Exception ex)
                    {
                        _scope.MarkFaulted(ex);
                        throw;
                    }
                }, cancellationToken);

            private async Task<T> RunAsync<T>(
                IDictionary<string, object?> userContext, Func<IDictionary<string, object?>, Task<T>> call, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(userContext);
                await _turn.WaitAsync(cancellationToken);
                try
                {
                    if (_ended)
                        throw new InvalidOperationException("The workflow transaction has ended; it accepts no more calls.");
                    var context = UserContexts.Copy(userContext);
                    context[OperationWriteScope.ContextKey] = _scope;
                    // The request's operation id names one write of its own, not a step of this one.
                    OperationIdConfig.Carry(context, null);
                    return await call(context);
                }
                finally
                {
                    _turn.Release();
                }
            }
        }

        private async Task<object?> MutateAsync(
            string table, string action, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(table)) throw new ArgumentException("Table name is required.", nameof(table));
            if (values is null) throw new ArgumentNullException(nameof(values));
            if (userContext is null) throw new ArgumentNullException(nameof(userContext));

            return await MutateAsync(await ResolveTableAsync(table), action, values, userContext, cancellationToken);
        }

        /// <summary>Runs the mutation and returns its field's value: a key, or a count for a delete.</summary>
        private async Task<object?> MutateAsync(
            IDbTable dbTable, string action, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
        {
            var fields = ToFieldMap(values, dbTable);
            if (fields.Count == 0)
                throw new ArgumentException($"No writable columns supplied for '{dbTable.DbName}'.", nameof(values));

            var literal = string.Join(", ", fields.Select(kv => $"{kv.Key}: {ToGraphQlLiteral(kv.Value)}"));
            var mutation = $"mutation {{ {dbTable.GraphQlName}({action}: {{ {literal} }}) }}";

            var result = await ExecuteAsync(mutation, userContext, cancellationToken);
            ThrowOnErrors(result);
            return result.Data is RootExecutionNode root
                   && root.ToValue() is IDictionary<string, object?> data
                   && data.TryGetValue(dbTable.GraphQlName, out var value)
                ? value
                : null;
        }

        private async Task<ExecutionResult> ExecuteAsync(
            string document, IDictionary<string, object?> userContext, CancellationToken cancellationToken)
        {
            var options = new ExecutionOptions
            {
                Query = document,
                RequestServices = _services,
                UserContext = userContext,
                CancellationToken = cancellationToken,
            };
            return await _executor.ExecuteAsync(options);
        }

        /// <summary>
        /// Resolves a table name, <c>schema.name</c> or a bare name that only one schema defines, to
        /// its model definition through the SAME endpoint resolution the document executor runs for
        /// this call. A first-endpoint pick here resolved tables against endpoint one while the
        /// document ran against the request's endpoint.
        /// </summary>
        private async Task<IDbTable> ResolveTableAsync(string table)
        {
            var model = (IDbModel)((await ResolveEndpointAsync())["model"]
                ?? throw new InvalidDataException("model not configured"));
            // A miss falls to the throwing lookup, which keeps the exception a C# caller sees and
            // says in the log whether the name is unknown or defined by more than one schema.
            return model.TryGetTableFromClientName(table, out var dbTable)
                ? dbTable
                : model.GetTableFromDbName(table);
        }

        private async Task<Inputs> ResolveEndpointAsync()
        {
            var httpContext = _services.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()?.HttpContext;
            return await BifrostDocumentExecutor.ResolveExtensionsAsync(_extensionsLoader, httpContext, _call);
        }

        private static Dictionary<string, object?> ToFieldMap(object values, IDbTable table)
        {
            var fields = new Dictionary<string, object?>();
            if (values is IDictionary<string, object?> dictionary)
            {
                foreach (var (key, value) in dictionary)
                    AddField(fields, table, key, value);
                return fields;
            }

            foreach (var property in values.GetType().GetProperties())
            {
                AddField(fields, table, property.Name, property.GetValue(values));
            }
            return fields;
        }

        private static void AddField(
            Dictionary<string, object?> fields,
            IDbTable table,
            string name,
            object? value)
        {
            var column = table.Columns.FirstOrDefault(c =>
                string.Equals(c.DbName, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.GraphQlName, name, StringComparison.OrdinalIgnoreCase));
            if (column is null)
                throw new ArgumentException(
                    $"'{name}' is not a column of '{table.DbName}'.", nameof(name));
            fields[column.GraphQlName] = value;
        }

        private static IReadOnlyList<IDictionary<string, object?>> ExtractRows(
            ExecutionResult result, string field)
        {
            ThrowOnErrors(result);
            if (result.Data is not RootExecutionNode root
                || root.ToValue() is not IDictionary<string, object?> data
                || !data.TryGetValue(field, out var paged)
                || paged is not IDictionary<string, object?> pagedMap
                || !pagedMap.TryGetValue("data", out var rows)
                || rows is not IEnumerable<object?> rowList)
            {
                return Array.Empty<IDictionary<string, object?>>();
            }

            return rowList
                .OfType<IDictionary<string, object?>>()
                .ToList();
        }

        /// <summary>
        /// Raises the document's errors as one exception. Its inner exception is the
        /// conflict error when one occurred, else the first error, so a caller reads the
        /// condition from <see cref="BifrostExecutionError.ErrorCode"/> on the chain: the
        /// joined messages can quote the caller's own values.
        /// </summary>
        private static void ThrowOnErrors(ExecutionResult result)
        {
            if (result.Errors is not { Count: > 0 } errors)
                return;
            var cause = errors.FirstOrDefault(e => e.Code == BifrostExecutionError.ConflictCode) ?? errors[0];
            throw new InvalidOperationException(string.Join("; ", errors.Select(e => e.Message)), cause);
        }

        /// <summary>
        /// Renders a CLR value as a GraphQL literal for embedding in a document.
        /// </summary>
        private static string ToGraphQlLiteral(object? value)
        {
            return value switch
            {
                null => "null",
                bool b => b ? "true" : "false",
                string s => ToGraphQlString(s),
                DateTime dt => ToGraphQlString(dt.ToString("o", CultureInfo.InvariantCulture)),
                DateTimeOffset dto => ToGraphQlString(dto.ToString("o", CultureInfo.InvariantCulture)),
                Guid g => ToGraphQlString(g.ToString()),
                byte or sbyte or short or ushort or int or uint or long or ulong
                    => Convert.ToString(value, CultureInfo.InvariantCulture)!,
                float f => f.ToString("R", CultureInfo.InvariantCulture),
                double d => d.ToString("R", CultureInfo.InvariantCulture),
                decimal m => m.ToString(CultureInfo.InvariantCulture),
                _ => ToGraphQlString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty),
            };
        }

        internal static string ToGraphQlString(string? value)
        {
            var builder = new StringBuilder(value?.Length + 2 ?? 2);
            builder.Append('"');
            foreach (var ch in value ?? string.Empty)
            {
                switch (ch)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    // Any other control character is illegal raw inside a GraphQL string.
                    case < ' ': builder.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture)); break;
                    default: builder.Append(ch); break;
                }
            }
            builder.Append('"');
            return builder.ToString();
        }
    }
}
