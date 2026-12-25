using DocuMind.Infrastructure;
using DocuMind.Infrastructure.AI;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddPersistence(builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Set ConnectionStrings__DefaultConnection to the PostgreSQL connection string."));
builder.Services.AddDocumentAI(builder.Configuration.GetSection("AIProvider").Get<AiOptions>() ?? new(),
    builder.Configuration["StorageRoot"] ?? Path.Combine(builder.Environment.ContentRootPath, ".local", "uploads"));

var app = builder.Build();
app.MapControllers();
app.Run();

public partial class Program { }
