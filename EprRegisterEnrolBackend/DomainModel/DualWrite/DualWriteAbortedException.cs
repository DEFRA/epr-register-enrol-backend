namespace EprRegisterEnrolBackend.DomainModel.DualWrite;

/// <summary>
/// RA-867: thrown by a unit of work's <c>work</c> to roll back everything it wrote and answer with
/// <see cref="Result"/>, for a refusal found only part way through (a concurrent change, or a call to another
/// service refusing its part). Unlike any other exception it is not a fault: it is not counted as a failure, and the
/// caller gets the work's own answer, not a 500. The message is not logged, so it may name ids.
/// </summary>
public class DualWriteAbortedException(IResult result, string message) : Exception(message)
{
    public IResult Result { get; } = result;
}
