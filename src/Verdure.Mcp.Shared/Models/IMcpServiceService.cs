namespace Verdure.Mcp.Shared.Models;

/// <summary>
/// Interface for MCP service management
/// </summary>
public interface IMcpServiceService
{
    Task<List<McpServiceDto>> GetServicesAsync(string? category = null, bool enabledOnly = true, CancellationToken cancellationToken = default);
    Task<PagedResult<McpServiceDto>> GetServicesPagedAsync(int page, int pageSize, string? category = null, bool enabledOnly = true, CancellationToken cancellationToken = default);
    Task<McpServiceDto?> GetServiceAsync(Guid id, CancellationToken cancellationToken = default);
    Task<List<McpCategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken = default);
    Task<McpServiceDto> CreateServiceAsync(McpServiceRequest request, string? userId, CancellationToken cancellationToken = default);
    Task<McpServiceDto?> UpdateServiceAsync(Guid id, McpServiceRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteServiceAsync(Guid id, CancellationToken cancellationToken = default);
}
