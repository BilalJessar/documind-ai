using System.ComponentModel.DataAnnotations;
using DocuMind.Application.Documents;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.API.Controllers;

[ApiController]
[Authorize(Roles = DeveloperAccess.Application)]
[Route("api/documents")]
[Route("api/v1/documents")]
public sealed class DocumentsController(IDocumentService documents) : ControllerBase
{
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(IDocumentService.MaxBytes + 65536)]
    [ProducesResponseType<DocumentInfo>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Upload(IFormFile file, CancellationToken token)
    {
        await using var stream = file.OpenReadStream();
        var result = await documents.UploadAsync(file.FileName, file.ContentType, stream, token);
        return result.Status switch
        {
            UploadStatus.Accepted => Accepted($"{Request.PathBase}{Request.Path.Value!.TrimEnd('/')}/{result.Document!.Id}", result.Document),
            UploadStatus.Duplicate => Conflict(new ProblemDetails
            {
                Status = 409, Title = "Document already exists.",
                Extensions = { ["documentId"] = result.Document?.Id }
            }),
            UploadStatus.TooLarge => Problem(statusCode: 413, title: "The file exceeds 25 MiB."),
            UploadStatus.WorkspaceFull => Problem(statusCode: 409, title: result.Error),
            _ => Problem(statusCode: 400, title: "Invalid document.", detail: result.Error)
        };
    }

    [HttpGet]
    public Task<DocumentPage> List(CancellationToken token, [Range(1, 10000000)] int page = 1,
        [Range(1, 100)] int pageSize = 20) => documents.ListAsync(page, pageSize, token);

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<DocumentInfo>> Get(Guid id, CancellationToken token) =>
        await documents.FindAsync(id, token) is { } found ? Ok(found) : NotFound();

    [HttpPost("{id:guid}/reprocess")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Reprocess(Guid id, CancellationToken token)
    {
        var path = Request.Path.Value!.TrimEnd('/');
        return await documents.ReprocessAsync(id, token) switch
        {
            ReprocessStatus.Accepted => Accepted(Request.PathBase + path[..path.LastIndexOf('/')]),
            ReprocessStatus.NotFound => NotFound(),
            ReprocessStatus.MissingSource => Problem(statusCode: 409, title: "Original upload is missing. Restore the file before retrying."),
            _ => Problem(statusCode: 409, title: "Only failed documents can be reprocessed.")
        };
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken token) =>
        await documents.DeleteAsync(id, token) ? NoContent() : NotFound();
}
