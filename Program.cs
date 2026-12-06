using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<HuggingFaceVisitService>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapMethods("/health", ["HEAD"], () => Results.Ok());

app.MapPost("/trigger", (HttpRequest request, IConfiguration configuration, HuggingFaceVisitService visitService) =>
{
    var expectedKey = configuration["API_SECRET_KEY"];
    var suppliedKey = request.Headers["X-Api-Key"].ToString();
    var authorized = !string.IsNullOrEmpty(expectedKey)
       && request.Headers.ContainsKey("X-Api-Key")
       && CryptographicOperations.FixedTimeEquals(
           Encoding.UTF8.GetBytes(suppliedKey),
           Encoding.UTF8.GetBytes(expectedKey));

    if (!authorized)
    {
       return Results.Json(new { success = false, error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    if (!visitService.TryStartVisit(configuration, app.Lifetime.ApplicationStopping))
    {
        return Results.Json(new { success = false, error = "visit already in progress" }, statusCode: StatusCodes.Status409Conflict);
    }

    return Results.Accepted(value: new { success = true, status = "started" });
});

app.Run();
