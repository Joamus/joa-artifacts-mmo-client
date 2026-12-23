using System.Text.Json.Serialization;
using Api.Endpoints;
using Application;
using Application.Jobs.Chores;
using Application.Services;
using Application.Services.ApiServices;
using Infrastructure;
using JoaArtifactsMMOClient.Application.Game;
using JoaArtifactsMMOClient.Infrastructure;
using Microsoft.OpenApi.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

builder
    .Services.AddEndpointsApiExplorer()
    .AddSwaggerGen(opt =>
    {
        opt.SwaggerDoc(
            "v1",
            new OpenApiInfo
            {
                Title = "Joas Artifacts Client",
                Description = "Why play a game when you can automate it",
                Version = "v1",
            }
        );
    });
builder.Services.AddCors();
builder.Services.AddProblemDetails();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(options =>
{
    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

//convert Enums to Strings (instead of Integer) globally
JsonConvert.DefaultSettings = (
    () =>
    {
        var settings = new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver
            {
                NamingStrategy = new SnakeCaseNamingStrategy(),
            },
        };

        settings.Converters.Add(
            new StringEnumConverter { NamingStrategy = new SnakeCaseNamingStrategy() }
        );
        return settings;
    }
);

ILogger logger = AppLogger.loggerFactory.CreateLogger("Program");

logger.LogInformation($"Environment: {builder.Environment.EnvironmentName}");

string accountName = builder.Configuration["AccountName"]!;

if (string.IsNullOrWhiteSpace(accountName))
{
    throw new Exception("Account name not found");
}

string token = builder.Configuration["ApiToken"]!;

if (string.IsNullOrWhiteSpace(token))
{
    throw new Exception("API Token not found");
}

bool beta = builder.Configuration.GetValue<bool>("Beta");

logger.LogInformation($"Accountname: {accountName}");

GameState? gameState = SetupGameServiceProvider(builder.Services, token, accountName);

var app = builder.Build();

GameServiceProvider.SetInstance(app.Services);

app.UseExceptionHandler();

app.AddCharacterEndpoints();

app.UseSwagger();
app.UseSwaggerUI(opt =>
{
    opt.SwaggerEndpoint("/swagger/v1/swagger.json", "Joas Artifacts MMO Client");
});

// Bind the "Characters" section to a list of CharacterConfig
var characters = new List<CharacterConfig>();

builder.Configuration.GetSection("Characters").Bind(characters);

GameLoader loader = new GameLoader();

await gameState.LoadAll(characters);

_ = app.RunAsync();

await loader.Start();

GameState SetupGameServiceProvider(IServiceCollection collection, string token, string accountName)
{
    ApiRequester apiRequester = new ApiRequester(token, beta);
    AccountRequester accountRequester = new AccountRequester(apiRequester, accountName, logger);

    collection.AddSingleton(apiRequester);
    collection.AddSingleton(accountRequester);

    gameState = new GameState(accountRequester, apiRequester);

    collection.AddSingleton(gameState);

    return gameState;
}

// Define a class to represent a character
public record CharacterConfig
{
    public string Name { get; set; } = "";
    public List<string> Roles { get; set; } = [];

    // [System.Text.Json.Serialization.JsonConverter(typeof(StringEnumConverter))]
    public List<CharacterChore> Chores { get; set; } = [];

    public bool SupportRole { get; set; } = false;

    public bool AI { get; set; } = true;
}
