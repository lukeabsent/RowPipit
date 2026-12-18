namespace RowPipit.Engine.Abstractions;

internal sealed class EngineMutationConflictException : InvalidOperationException
{
    public EngineMutationConflictException(string message)
        : base(message)
    {
    }
}
