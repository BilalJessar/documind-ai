using DocuMind.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddPersistence(builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Set ConnectionStrings__DefaultConnection to the PostgreSQL connection string."));

var app = builder.Build();
app.MapControllers();
app.Run();

public partial class Program { }
