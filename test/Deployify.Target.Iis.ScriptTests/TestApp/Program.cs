// Deployed by the IIS script tests. CRASH=1 makes it fail at start-up, as a broken release would;
// the other endpoints show what IIS handed the app.
if (Environment.GetEnvironmentVariable("CRASH") == "1")
{
    throw new InvalidOperationException("start-up failure requested with CRASH=1");
}

var app = WebApplication.CreateBuilder(args).Build();
app.MapGet("/", () => Environment.GetEnvironmentVariable("GREETING") ?? "ok");
app.MapGet("/env/{name}", (string name) => Environment.GetEnvironmentVariable(name) ?? "");
app.MapGet("/whoami", () => Environment.UserDomainName + "\\" + Environment.UserName);
app.MapGet("/read", (string path) =>
{
    try
    {
        return Results.Text(File.ReadAllText(path));
    }
    catch (UnauthorizedAccessException)
    {
        return Results.StatusCode(403);
    }
});
app.Run();
