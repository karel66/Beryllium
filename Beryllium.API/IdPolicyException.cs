namespace Beryllium.API
{
    /// <summary>
    /// Thrown by <see cref="IIdGenerator.NextIdAsync"/> when a policy cannot issue IDs for a reason that trying again will
    /// not fix: there is no such policy, the WriterAccount has no rights to it, or its values make no sense. Like any
    /// exception other than <see cref="TransientHandlerException"/>, it drops the change when the handler lets it go.
    /// </summary>
    public sealed class IdPolicyException(string message, Exception? innerException = null) : Exception(message, innerException)
    {
    }
}