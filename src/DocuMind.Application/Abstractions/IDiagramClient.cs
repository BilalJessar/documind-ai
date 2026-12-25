namespace DocuMind.Application.Abstractions;

public interface IDiagramClient
{
    bool IsEnabled { get; }
    Task<byte[]> RenderAsync(string answer, CancellationToken cancellationToken);
}
