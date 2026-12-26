using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace DocuMind.API.Controllers;

public sealed record ChatRequest([Required, StringLength(4000)] string Question, Guid? DocumentId = null);

[ApiController]
[Authorize(Roles = DeveloperAccess.Application)]
[EnableRateLimiting("chat")]
[Route("api/chat")]
[Route("api/v1/chat")]
public sealed class ChatController(IRagService rag, IDiagramClient diagrams) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [HttpPost("ask")]
    public Task<ChatResponseDto> Ask(ChatRequest request, CancellationToken cancellationToken) =>
        rag.AskAsync(request.Question.Trim(), request.DocumentId, cancellationToken);

    [HttpPost("stream")]
    [Produces("text/event-stream")]
    public async Task Stream(ChatRequest request, CancellationToken cancellationToken)
    {
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
        await foreach (var chunk in rag.StreamAsync(request.Question.Trim(), request.DocumentId, cancellationToken))
        {
            var data = chunk.Citations is null
                ? JsonSerializer.Serialize(new { text = chunk.Text, answerSource = chunk.AnswerSource }, JsonOptions)
                : JsonSerializer.Serialize(chunk.Citations, JsonOptions);
            var eventName = chunk.Citations is null ? "token" : "[CITATIONS]";
            await Response.WriteAsync($"event: {eventName}\ndata: {data}\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }
    }

    [HttpPost("diagram")]
    public async Task<IActionResult> Diagram(ChatRequest request, CancellationToken cancellationToken)
    {
        if (!diagrams.IsEnabled) return NotFound();
        var result = await rag.AskAsync("List the process steps in order, one per line. " + request.Question.Trim(),
            request.DocumentId, cancellationToken);
        if (result.Citations.Count == 0) return UnprocessableEntity(result);
        var svg = await diagrams.RenderAsync(result.Answer, cancellationToken);
        Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(svg, "image/svg+xml", "process.svg");
    }
}
