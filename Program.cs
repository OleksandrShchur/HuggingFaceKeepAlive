using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<HuggingFaceVisitService>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapMethods("/health", ["HEAD"], () => Results.Ok());

app.MapPost("/trigger", async (HttpRequest request, IConfiguration configuration, HuggingFaceVisitService visitService) =>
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

    var result = await visitService.VisitAsync(configuration, request.HttpContext.RequestAborted);

    if (result.Busy)
    {
        return Results.Json(new { success = false, error = "visit already in progress" }, statusCode: StatusCodes.Status409Conflict);
    }

    if (!result.Success)
    {
        return Results.Json(new { success = false, error = result.Error }, statusCode: StatusCodes.Status500InternalServerError);
    }

    return Results.Ok(new
    {
        success = true,
        spaceUrl = result.SpaceUrl,
        status = result.Status,
        durationMs = result.DurationMs
    });
});

app.Run();
