namespace DocuMind.Infrastructure.DocumentProcessing;

public sealed class DocumentStorage(string rootDirectory)
{
    private readonly string _root = Path.GetFullPath(rootDirectory);

    // Never use the uploaded file name as part of a filesystem path.
    public string PathFor(Guid documentId) => Path.Combine(_root, documentId.ToString("N"));
}
