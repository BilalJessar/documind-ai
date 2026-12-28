using DocuMind.Domain.Common;
using DocuMind.Domain.Entities;
using DocuMind.Domain.Enums;

namespace DocuMind.UnitTests;

public class DocumentTests
{
    private readonly Document _document = new("policy.txt", "text/plain", 10, new string('A', 64));

    [Fact]
    public void Completed_documents_cannot_be_reprocessed()
    {
        Assert.Equal(DocumentStatus.Pending, _document.Status);
        _document.MarkAsProcessing();
        Assert.Equal(DocumentStatus.Processing, _document.Status);
        _document.MarkAsCompleted(2);
        Assert.Throws<DomainException>(_document.Requeue);
        Assert.Equal(DocumentStatus.Completed, _document.Status);
        Assert.Equal(2, _document.TotalChunks);
        Assert.NotNull(_document.ProcessedAtUtc);
        Assert.Throws<DomainException>(_document.MarkAsProcessing);
        Assert.Throws<DomainException>(() => _document.MarkAsFailed("late failure"));
    }

    [Fact]
    public void Only_a_failed_document_can_be_requeued_and_clears_failure_metadata()
    {
        _document.MarkAsProcessing();
        _document.MarkAsFailed("empty file");
        Assert.Equal(DocumentStatus.Failed, _document.Status);
        Assert.Equal("empty file", _document.ErrorMessage);
        Assert.Throws<DomainException>(() => _document.MarkAsCompleted(1));
        Assert.Throws<DomainException>(_document.MarkAsProcessing);
        _document.Requeue();
        Assert.Equal(DocumentStatus.Pending, _document.Status);
        Assert.Null(_document.ErrorMessage);
        Assert.Null(_document.ProcessedAtUtc);
        Assert.Throws<DomainException>(_document.Requeue);
        _document.MarkAsProcessing();
        Assert.Throws<DomainException>(_document.Requeue);
    }

    [Fact]
    public void Cannot_complete_without_processing_and_chunks()
    {
        Assert.Throws<DomainException>(() => _document.MarkAsCompleted(1));
        Assert.Throws<DomainException>(() => _document.MarkAsFailed("early"));
        _document.MarkAsProcessing();
        Assert.Throws<DomainException>(_document.MarkAsProcessing);
        Assert.Throws<DomainException>(() => _document.MarkAsCompleted(0));
        Assert.Equal(DocumentStatus.Processing, _document.Status);
    }

    [Fact]
    public void Result_distinguishes_values_from_expected_errors()
    {
        var success = Result<int>.Success(3);
        Assert.True(success.IsSuccess);
        Assert.Equal(3, success.Value);
        var error = new Error("unsupported", "Unsupported file type");
        var failure = Result<int>.Failure(error);
        Assert.False(failure.IsSuccess);
        Assert.Equal(error, failure.Error);
        Assert.Throws<InvalidOperationException>(() => failure.Value);
    }
}
