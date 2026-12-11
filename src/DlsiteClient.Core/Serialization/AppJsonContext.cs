using System.Text.Json.Serialization;
using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;

namespace DlsiteClient.Core.Serialization;

/// <summary>AOT-safe JSON — no reflection serializer under Native AOT.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(BackupMetadata))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(LoginResponseDto))]
[JsonSerializable(typeof(MetaDto))]
[JsonSerializable(typeof(PurchaseListResponseDto))]
[JsonSerializable(typeof(List<ProductDto>))]
[JsonSerializable(typeof(ProductDetailEnvelopeDto))]
[JsonSerializable(typeof(List<ProductDetailDto>))]
[JsonSerializable(typeof(WorkTypeResponseDto))]
[JsonSerializable(typeof(GitHubReleaseDto))]
public partial class AppJsonContext : JsonSerializerContext;
