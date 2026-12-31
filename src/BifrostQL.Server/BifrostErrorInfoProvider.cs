using BifrostQL.Core.Resolvers;
using GraphQL;
using GraphQL.Execution;

namespace BifrostQL.Server
{
    /// <summary>
    /// Writes an error's <c>extensions</c>. GraphQL.NET's own provider puts a code for every .NET
    /// exception behind the error into <c>codes</c>, and into <c>code</c> too when the error has none of its own
    /// (<c>FORMAT</c>, <c>SQLITE</c>), which tells a client what the server is built of.
    /// <see cref="BifrostGraphQlError"/> says which codes go on the wire.
    /// </summary>
    internal sealed class BifrostErrorInfoProvider : ErrorInfoProvider
    {
        public override ErrorInfo GetInfo(ExecutionError executionError)
        {
            var info = base.GetInfo(executionError);
            if (info.Extensions is { } extensions && extensions.TryGetValue("code", out var code) && Equals(code, executionError.Code))
                extensions["code"] = BifrostGraphQlError.WireCode(executionError);
            return info;
        }

        protected override IEnumerable<string> GetCodesForError(ExecutionError executionError)
            => BifrostGraphQlError.WireCodes(executionError);
    }
}
