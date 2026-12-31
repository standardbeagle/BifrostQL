using BifrostQL.Core.Model;

namespace BifrostQL.Server
{
    /// <summary>
    /// An endpoint's own configuration keeps it from loading, found by a step that reads no
    /// database: its provider has no registered factory, a metadata rule does not parse, the schema
    /// cannot be built from the model. The request pipeline answers it as it answers a model its
    /// validation refuses (<see cref="ModelConfigValidationException"/>), not as a failed connection.
    /// </summary>
    internal sealed class EndpointConfigurationException(Exception cause)
        : InvalidOperationException(cause.Message, cause)
    {
        /// <summary>
        /// Runs a load step that reads no database. Whatever it throws is a configuration fault; a
        /// <see cref="ModelConfigValidationException"/> says so already and passes as it is.
        /// </summary>
        public static T From<T>(Func<T> step)
        {
            try
            {
                return step();
            }
            catch (Exception ex) when (ex is not ModelConfigValidationException)
            {
                throw new EndpointConfigurationException(ex);
            }
        }
    }
}
