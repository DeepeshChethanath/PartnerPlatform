using Azure;
using Azure.Identity;
using Azure.ResourceManager;
using Azure.ResourceManager.ApiManagement;
using Azure.ResourceManager.ApiManagement.Models;
using Dapper;
using Microsoft.Data.SqlClient;
using PartnerPlatform.Domain;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

//connectionstring
builder.Services.AddTransient<SqlConnection>(sp =>
{
    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
    return new SqlConnection(connectionString);
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.MapGet("/health/db", async (SqlConnection connection) =>
{
    var result = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PARTNERS");
    return Results.Ok(new { Count = result });
});

app.MapPost("/partners", async (SqlConnection connection, PartnerConfig partner) =>
{
    string sql = "INSERT INTO [dbo].[Partners]([Id],[PartnerName],[PartnerCode],[BackendBaseUrl],[IsActive],[AuthType],[RequestHeader],[Issuer],[KeyVaultSecretName],[Calls],[RenewalPeriod]) VALUES(@Id ,@PartnerName,@PartnerCode,@BackendBaseUrl,@IsActive,@AuthType,@RequestHeader,@Issuer,@KeyVaultSecretName,@Calls,@RenewalPeriod)";
    var parameters = new
    {
        Id = Guid.NewGuid(),
        PartnerName = partner.PartnerName,
        PartnerCode = partner.PartnerCode,
        BackendBaseUrl = partner.BackendBaseUrl,
        IsActive = partner.IsActive,
        AuthType = partner.AuthConfig.Type.ToString(),
        RequestHeader = partner.AuthConfig.RequestHeader,
        Issuer = partner.AuthConfig.Issuer,
        KeyVaultSecretName = partner.AuthConfig.KeyVaultSecretName,
        Calls = partner.RateLimiting.Calls,
        RenewalPeriod = partner.RateLimiting.RenewalPeriod
    };
    var result = await connection.ExecuteAsync(sql, parameters);

    return Results.Created($"/partners/{partner.PartnerCode}", new { NoOfRowsInserted = result });
});

app.MapGet("/partner/{code}", async (SqlConnection connection, string code) =>
{
    string sql = "Select Id, PartnerName, PartnerCode, BackendBaseUrl, IsActive, AuthType, RequestHeader, Issuer, KeyVaultSecretName, Calls, RenewalPeriod FROM [partnerplatform].[dbo].[Partners] where Partnercode = @PartnerCode ";
    var result = await connection.QueryAsync<PartnerConfig, AuthConfig, RateLimit, PartnerConfig>(
    sql,
    (partner, auth, rateLimit) =>
    {
        partner.AuthConfig = auth;
        partner.RateLimiting = rateLimit;
        return partner;
    },
    new { PartnerCode = code },
    splitOn: "AuthType,Calls"
);
    return Results.Ok(result);
});

app.MapPost("/partners/{code}/contract-mappings", async (
    SqlConnection connection, string code, List<ContractMapping> mappings) =>
{
    connection.Open();
    using var transaction = connection.BeginTransaction();
    try
    {
        const string getPartnerIdSql = "SELECT Id FROM Partners WHERE PartnerCode = @PartnerCode";
        var partnerId = await connection.QueryFirstOrDefaultAsync<Guid?>(getPartnerIdSql, new { PartnerCode = code }, transaction);

        if (partnerId is null)
            return Results.NotFound($"Partner '{code}' not found.");

        const string insertContractMappingSql = @"
        INSERT INTO ContractMappings (Id, PartnerId, SourceOperationId, TargetPath, TargetHttpMethod)
        VALUES (@Id, @PartnerId, @SourceOperationId, @TargetPath, @TargetHttpMethod)";

        const string insertFieldMappingSql = @"
        INSERT INTO FieldMappings (Id, ContractMappingId, Direction, SourceField, TargetField, Transform, TransformArgs)
        VALUES (@Id, @ContractMappingId, @Direction, @SourceField, @TargetField, @Transform, @TransformArgs)";

        foreach (var mapping in mappings)
        {
            var contractMappingId = Guid.NewGuid();

            await connection.ExecuteAsync(insertContractMappingSql, new
            {
                Id = contractMappingId,
                PartnerId = partnerId,
                mapping.SourceOperationId,
                mapping.TargetPath,
                mapping.TargetHttpMethod
            }, transaction);

            foreach (var field in mapping.RequestMappings)
            {
                await connection.ExecuteAsync(insertFieldMappingSql, new
                {
                    Id = Guid.NewGuid(),
                    ContractMappingId = contractMappingId,
                    Direction = "Request",
                    field.SourceField,
                    field.TargetField,
                    Transform = field.Transform.ToString(),
                    field.TransformArgs
                }, transaction);
            }

            foreach (var field in mapping.ResponseMappings)
            {
                await connection.ExecuteAsync(insertFieldMappingSql, new
                {
                    Id = Guid.NewGuid(),
                    ContractMappingId = contractMappingId,
                    Direction = "Response",
                    field.SourceField,
                    field.TargetField,
                    Transform = field.Transform.ToString(),
                    field.TransformArgs
                }, transaction);
            }
        }
        transaction.Commit();
        return Results.Created($"/partners/{code}/contract-mappings", new { inserted = mappings.Count });
    }
    catch
    {
        transaction.Rollback();
        throw;
    }
});

app.MapGet("/partners/{code}/full", async (SqlConnection connection, string code) =>
{
    // 1. Partner + AuthConfig + RateLimit (multi-mapping, same as before)
    const string partnerSql = "SELECT * FROM Partners WHERE PartnerCode = @PartnerCode";

    var partner = (await connection.QueryAsync<PartnerConfig, AuthConfig, RateLimit, PartnerConfig>(
        partnerSql,
        (p, auth, rl) => { p.AuthConfig = auth; p.RateLimiting = rl; return p; },
        new { PartnerCode = code },
        splitOn: "AuthType,Calls"
    )).FirstOrDefault();

    if (partner is null)
        return Results.NotFound($"Partner '{code}' not found.");

    // 2. All contract mappings for this partner
    const string mappingsSql = "SELECT * FROM ContractMappings WHERE PartnerId = @PartnerId";
    var contractMappings = (await connection.QueryAsync<ContractMapping>(mappingsSql, new { PartnerId = partner.Id })).ToList();

    if (contractMappings.Count == 0)
    {
        partner.ContractMappings = contractMappings; // empty list, fine
        return Results.Ok(partner);
    }

    // 3. All field mappings for all those contract mappings, one query
    var contractMappingIds = contractMappings.Select(cm => cm.Id).ToList();

    const string fieldsSql = "SELECT * FROM FieldMappings WHERE ContractMappingId IN @ContractMappingIds";
    var allFields = await connection.QueryAsync<FieldMappingRow>(fieldsSql, new { ContractMappingIds = contractMappingIds });

    // 4. Stitch: group field mappings by their parent ContractMappingId, then split by Direction
    var fieldsByContractMapping = allFields.ToLookup(f => f.ContractMappingId);

    foreach (var cm in contractMappings)
    {
        var fields = fieldsByContractMapping[cm.Id];

        cm.RequestMappings = fields
            .Where(f => f.Direction == "Request")
            .Select(f => new FieldMapping
            {
                SourceField = f.SourceField,
                TargetField = f.TargetField,
                Transform = Enum.Parse<FieldTransform>(f.Transform),
                TransformArgs = f.TransformArgs
            }).ToList();

        cm.ResponseMappings = fields
            .Where(f => f.Direction == "Response")
            .Select(f => new FieldMapping
            {
                SourceField = f.SourceField,
                TargetField = f.TargetField,
                Transform = Enum.Parse<FieldTransform>(f.Transform),
                TransformArgs = f.TransformArgs
            }).ToList();
    }

    partner.ContractMappings = contractMappings;
    return Results.Ok(partner);
});

app.MapPost("/test/provision-apim", async () =>
{
    var testPartner = new PartnerConfig
    {
        PartnerCode = "acme-logistics",
        PartnerName = "Acme Logistics",
        RateLimiting = new RateLimit { Calls = 60, RenewalPeriod = 60 }
    };

    await ProvisionApimProduct(testPartner);
    return Results.Ok("Provisioning attempted — check console output and the APIM portal.");
});

app.Run();

async Task ProvisionApimProduct(PartnerConfig partner)
{
    var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
    {
        TenantId = "0b1fc3a8-d27a-47fe-a548-676a94d3e460"
    });
    var armClient = new ArmClient(credential);

    string subscriptionId = "5a04e5df-4c35-4e7e-88b3-247656b8cccc";
    string resourceGroupName = "partner-platform";
    string apimServiceName = "partner-platform-apim";

    var apimResourceId = ApiManagementServiceResource.CreateResourceIdentifier(
        subscriptionId, resourceGroupName, apimServiceName);

    ApiManagementServiceResource apimService = armClient.GetApiManagementServiceResource(apimResourceId);

    var productData = new ApiManagementProductData
    {
        DisplayName = partner.PartnerName,
        Description = $"Auto-provisioned product for {partner.PartnerCode}",
        State = ApiManagementProductState.NotPublished
        // whatever the real subscription-required property turned out to be, keep it here
    };

    var productCollection = apimService.GetApiManagementProducts();
    var productResult = await productCollection.CreateOrUpdateAsync(
        WaitUntil.Completed, partner.PartnerCode, productData);

    ApiManagementProductResource product = productResult.Value;

    // Generate the policy XML from the partner's actual stored rate limit
    string policyXml = $@"<policies>
    <inbound>
        <rate-limit calls=""{partner.RateLimiting.Calls}"" renewal-period=""{partner.RateLimiting.RenewalPeriod}"" />
        <base />
    </inbound>
    <backend>
        <base />
    </backend>
    <outbound>
        <base />
    </outbound>
    <on-error>
        <base />
    </on-error>
</policies>";

    var policyCollection = product.GetApiManagementProductPolicies();

    var policyData = new PolicyContractData
    {
        Value = policyXml
    };

    await policyCollection.CreateOrUpdateAsync(WaitUntil.Completed, PolicyName.Policy, policyData);

    Console.WriteLine($"Product '{partner.PartnerCode}' provisioned with rate limit {partner.RateLimiting.Calls}/{partner.RateLimiting.RenewalPeriod}s.");
}

//async Task ProvisionApimProduct(PartnerConfig partner)
//{
//    var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
//    {
//        TenantId = "0b1fc3a8-d27a-47fe-a548-676a94d3e460"
//    });
//    var armClient = new ArmClient(credential);

//    string subscriptionId = "5a04e5df-4c35-4e7e-88b3-247656b8cccc";
//    string resourceGroupName = "partner-platform";
//    string apimServiceName = "partner-platform-apim";

//    var apimResourceId = ApiManagementServiceResource.CreateResourceIdentifier(
//        subscriptionId, resourceGroupName, apimServiceName);

//    ApiManagementServiceResource apimService = armClient.GetApiManagementServiceResource(apimResourceId);

//    // Create or update the Product for this partner
//    var productData = new ApiManagementProductData
//    {
//        DisplayName = partner.PartnerName,
//        Description = $"Auto-provisioned product for {partner.PartnerCode}",
//        State = ApiManagementProductState.NotPublished
//    };

//    var productCollection = apimService.GetApiManagementProducts();
//    var productResult = await productCollection.CreateOrUpdateAsync(
//        Azure.WaitUntil.Completed, partner.PartnerCode, productData);

//    Console.WriteLine($"Product '{partner.PartnerCode}' provisioned: {productResult.Value.Data.DisplayName}");
//}
