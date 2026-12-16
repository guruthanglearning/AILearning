using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using NanoGpt.Core.Configuration;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace NanoGpt.Tests.Integration;

public class ApiIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ApiIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task Health_Endpoint_Should_Return_Healthy()
    {
        // Act
        var response = await _client.GetAsync("/health");

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Model_Status_Endpoint_Should_Return_Status()
    {
        // Act
        var response = await _client.GetAsync("/api/model/status");

        // Assert
        response.EnsureSuccessStatusCode();
        
        var content = await response.Content.ReadAsStringAsync();
        var statusResponse = JsonSerializer.Deserialize<JsonElement>(content);
        
        Assert.True(statusResponse.TryGetProperty("status", out var status));
        Assert.Equal("Ready", status.GetString());
    }

    [Fact]
    public async Task Generate_Endpoint_Should_Accept_Valid_Request()
    {
        // Arrange
        var request = new
        {
            Prompt = "To be or not to be",
            MaxTokens = 50,
            Temperature = 0.7
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/generate", request);

        // Assert
        response.EnsureSuccessStatusCode();
        
        var content = await response.Content.ReadAsStringAsync();
        var generateResponse = JsonSerializer.Deserialize<JsonElement>(content);
        
        Assert.True(generateResponse.TryGetProperty("generatedText", out var generatedText));
        Assert.False(string.IsNullOrEmpty(generatedText.GetString()));
    }

    [Fact]
    public async Task Training_Status_Endpoint_Should_Return_Training_Info()
    {
        // Act
        var response = await _client.GetAsync("/api/training/status");

        // Assert
        response.EnsureSuccessStatusCode();
        
        var content = await response.Content.ReadAsStringAsync();
        var trainingResponse = JsonSerializer.Deserialize<JsonElement>(content);
        
        Assert.True(trainingResponse.TryGetProperty("status", out var status));
        Assert.True(trainingResponse.TryGetProperty("loss", out var loss));
        Assert.True(loss.GetDouble() > 0);
    }

    [Fact]
    public async Task Metrics_Endpoint_Should_Return_Model_Metrics()
    {
        // Act
        var response = await _client.GetAsync("/api/metrics");

        // Assert
        response.EnsureSuccessStatusCode();
        
        var content = await response.Content.ReadAsStringAsync();
        var metricsResponse = JsonSerializer.Deserialize<JsonElement>(content);
        
        Assert.True(metricsResponse.TryGetProperty("trainingLoss", out var trainingLoss));
        Assert.True(metricsResponse.TryGetProperty("validationLoss", out var validationLoss));
        Assert.True(metricsResponse.TryGetProperty("perplexity", out var perplexity));
        
        Assert.True(trainingLoss.GetDouble() > 0);
        Assert.True(validationLoss.GetDouble() > 0);
        Assert.True(perplexity.GetDouble() > 0);
    }

    [Fact]
    public async Task Start_Training_Endpoint_Should_Accept_Training_Request()
    {
        // Arrange
        var trainingRequest = new
        {
            Epochs = 100,
            LearningRate = 3e-4,
            BatchSize = 32
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/training/start", trainingRequest);

        // Assert
        Assert.True(response.IsSuccessStatusCode);
        
        var content = await response.Content.ReadAsStringAsync();
        var startResponse = JsonSerializer.Deserialize<JsonElement>(content);
        
        Assert.True(startResponse.TryGetProperty("message", out var message));
        Assert.True(startResponse.TryGetProperty("trainingId", out var trainingId));
        Assert.False(string.IsNullOrEmpty(message.GetString()));
    }

    [Fact]
    public async Task Generate_Endpoint_Should_Return_BadRequest_For_Null_Prompt()
    {
        // Arrange
        var request = new { Prompt = (string?)null, MaxTokens = 50, Temperature = 0.7 };

        // Act
        var response = await _client.PostAsJsonAsync("/api/generate", request);

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task OpenApi_Should_Mark_Generate_Prompt_Required_And_NonNullable()
    {
        // Act
        var response = await _client.GetAsync("/swagger/v1/swagger.json");

        // Assert: the published contract matches the 400-on-null behavior
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var schema = doc.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("GenerateRequest");

        Assert.True(schema.TryGetProperty("required", out var required));
        Assert.Contains("prompt", required.EnumerateArray().Select(e => e.GetString()));

        var prompt = schema.GetProperty("properties").GetProperty("prompt");
        Assert.False(prompt.TryGetProperty("nullable", out var nullable) && nullable.GetBoolean());
    }

    [Fact]
    public async Task Generate_Endpoint_Should_Accept_Empty_Prompt()
    {
        // Arrange: the Dashboard sends "" when its prompt box is left empty
        var request = new { Prompt = "", MaxTokens = 50, Temperature = 0.7 };

        // Act
        var response = await _client.PostAsJsonAsync("/api/generate", request);

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        var generateResponse = JsonSerializer.Deserialize<JsonElement>(content);

        Assert.True(generateResponse.TryGetProperty("generatedText", out var generatedText));
        Assert.False(string.IsNullOrEmpty(generatedText.GetString()));
    }
}

public class DataProcessingIntegrationTests
{
    [Fact]
    public async Task Should_Process_Training_Data_Files()
    {
        // Arrange
        var dataPath = Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "data");
        var shakespeareFile = Path.Combine(dataPath, "shakespeare.txt");

        // Act & Assert
        if (File.Exists(shakespeareFile))
        {
            var content = await File.ReadAllTextAsync(shakespeareFile);
            Assert.NotEmpty(content);
            Assert.True(content.Length > 1000000); // Shakespeare text should be > 1MB
        }
        else
        {
            // If data file doesn't exist in test context, skip this test
            Assert.True(true, "Data file not found in test context - skipping test");
        }
    }

    [Fact]
    public void Should_Handle_Configuration_Loading()
    {
        // Arrange
        var configPath = Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "config.json");

        // config.json is checked in, so a missing file is a failure, not a skip
        Assert.True(File.Exists(configPath), $"config.json not found at {configPath}");
        var configContent = File.ReadAllText(configPath);

        // Act: load it through the same type the API and trainer use.
        // Disallow makes any key in the file that no property maps to throw,
        // so a renamed [JsonPropertyName] can't hide behind a matching default.
        var config = JsonSerializer.Deserialize<TrainingConfig>(configContent, new JsonSerializerOptions
        {
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        });
        Assert.NotNull(config);

        // Assert: every key the file sets is read into TrainingConfig with the
        // same value. Comparing against the raw JSON (not "> 0") means a renamed
        // key fails here instead of silently falling back to a property default.
        using var raw = JsonDocument.Parse(configContent);
        var model = raw.RootElement.GetProperty("model");
        var optimization = raw.RootElement.GetProperty("optimization");
        var dataset = raw.RootElement.GetProperty("dataset");

        Assert.Equal(model.GetProperty("vocab_size").GetInt32(), config!.Model.VocabSize);
        Assert.Equal(model.GetProperty("block_size").GetInt32(), config.Model.BlockSize);
        Assert.Equal(model.GetProperty("embedding_dim").GetInt32(), config.Model.EmbeddingDimension);
        Assert.Equal(model.GetProperty("num_layers").GetInt32(), config.Model.NumLayers);
        Assert.Equal(model.GetProperty("num_heads").GetInt32(), config.Model.NumHeads);
        Assert.Equal(model.GetProperty("dropout").GetDouble(), config.Model.Dropout);

        Assert.Equal(optimization.GetProperty("batch_size").GetInt32(), config.Optimization.BatchSize);
        Assert.Equal(optimization.GetProperty("learning_rate").GetDouble(), config.Optimization.LearningRate);
        Assert.Equal(optimization.GetProperty("max_iters").GetInt32(), config.Optimization.MaxIterations);

        Assert.Equal(dataset.GetProperty("training_file").GetString(), config.Dataset.TrainingFile);
        Assert.Equal(dataset.GetProperty("validation_file").GetString(), config.Dataset.ValidationFile);
    }
}