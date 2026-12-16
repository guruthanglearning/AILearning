var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();

// API base address: the API_URL setting (environment variable or appsettings),
// e.g. http://nanogpt-api:8080 inside Docker Compose. Defaults to the local API.
var apiUrl = builder.Configuration["API_URL"];
if (string.IsNullOrWhiteSpace(apiUrl))
{
    apiUrl = "http://localhost:8080/";
}
if (!apiUrl.EndsWith('/'))
{
    apiUrl += "/"; // relative paths like "api/generate" need a trailing slash
}

// Add HTTP client for API calls
builder.Services.AddHttpClient("NanoGptApi", client =>
{
    client.BaseAddress = new Uri(apiUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});

// Liveness endpoint for the container health check
builder.Services.AddHealthChecks();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
    app.UseHttpsRedirection();
}

// Only use HTTPS redirection in production
app.UseStaticFiles();

app.UseRouting();

app.UseAuthorization();

app.MapRazorPages();
app.MapHealthChecks("/health");

app.Run();
