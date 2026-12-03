using System.Text;
using Dapper;
using MySqlConnector;
using Veimen_API.Data;
using Veimen_API.Models;
using Veimen_API.Models.Dtos;

namespace Veimen_API.Repositories;

public class EmailEvaluationDatasetRepository : IEmailEvaluationDatasetRepository
{
    private readonly DapperContext _context;

    public EmailEvaluationDatasetRepository(DapperContext context)
    {
        _context = context;
    }

    // Alias explícitos para que Dapper mapee snake_case a PascalCase. `from` es palabra
    // reservada de MySQL y se cita con backticks.
    private const string DetailColumns = @"
        id AS Id,
        scenario AS Scenario,
        `from` AS `From`,
        subject AS Subject,
        content AS Content,
        client_id AS ClientId,
        `order` AS `Order`,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt,
        created_by AS CreatedBy,
        updated_by AS UpdatedBy";

    private const string ListColumns = @"
        id AS Id,
        scenario AS Scenario,
        `from` AS `From`,
        subject AS Subject,
        LEFT(content, 2000) AS ContentPreview,
        client_id AS ClientId,
        `order` AS `Order`,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt";

    // Renumera 1..N los casos activos de un cliente según su orden actual.
    private const string RenumberClientQuery = @"
        UPDATE email_evaluation_dataset e
        INNER JOIN (
            SELECT id, ROW_NUMBER() OVER (ORDER BY `order` ASC, id ASC) AS position
            FROM email_evaluation_dataset
            WHERE client_id = @ClientId AND deleted = 0
        ) r ON r.id = e.id
        SET e.`order` = r.position";

    private const string NextOrderQuery = @"
        SELECT COALESCE(MAX(`order`), 0) + 1
        FROM email_evaluation_dataset
        WHERE client_id = @ClientId AND deleted = 0
        FOR UPDATE";

    public async Task<(IEnumerable<EmailEvaluationCaseListItem> Items, long TotalCount)> GetPagedAsync(
        int? clientId, string? scenario, string? search, int page, int pageSize)
    {
        var where = new StringBuilder(" WHERE deleted = 0");
        var parameters = new DynamicParameters();

        if (clientId.HasValue)
        {
            where.Append(" AND client_id = @ClientId");
            parameters.Add("ClientId", clientId.Value);
        }

        if (!string.IsNullOrWhiteSpace(scenario))
        {
            where.Append(" AND scenario = @Scenario");
            parameters.Add("Scenario", scenario.Trim());
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            // Substring literal sobre los campos visibles del caso. Se escapan los
            // comodines de LIKE con '!' como carácter de escape (misma convención
            // que ServiceRequestRepository).
            var pattern = "%" + search.Trim()
                .Replace("!", "!!")
                .Replace("%", "!%")
                .Replace("_", "!_") + "%";

            where.Append(@"
                AND (scenario LIKE @SearchPattern ESCAPE '!'
                  OR `from` LIKE @SearchPattern ESCAPE '!'
                  OR subject LIKE @SearchPattern ESCAPE '!')");
            parameters.Add("SearchPattern", pattern);
        }

        var itemsQuery = $@"
            SELECT {ListColumns}
            FROM email_evaluation_dataset
            {where}
            ORDER BY client_id ASC, `order` ASC, id ASC
            LIMIT @Limit OFFSET @Offset";

        var countQuery = $"SELECT COUNT(*) FROM email_evaluation_dataset{where}";

        parameters.Add("Limit", pageSize);
        parameters.Add("Offset", (page - 1) * pageSize);

        using var connection = _context.CreateConnection();
        var items = await connection.QueryAsync<EmailEvaluationCaseListItem>(itemsQuery, parameters);
        var totalCount = await connection.ExecuteScalarAsync<long>(countQuery, parameters);

        return (items, totalCount);
    }

    public async Task<IEnumerable<string>> GetScenariosAsync(int? clientId)
    {
        const string query = @"
            SELECT DISTINCT scenario
            FROM email_evaluation_dataset
            WHERE deleted = 0
              AND (@ClientId IS NULL OR client_id = @ClientId)
            ORDER BY scenario";

        using var connection = _context.CreateConnection();
        return await connection.QueryAsync<string>(query, new { ClientId = clientId });
    }

    public async Task<EmailEvaluationDataset?> GetByIdAsync(long id)
    {
        var query = $@"
            SELECT {DetailColumns}
            FROM email_evaluation_dataset
            WHERE id = @Id AND deleted = 0";

        using var connection = _context.CreateConnection();
        return await connection.QueryFirstOrDefaultAsync<EmailEvaluationDataset>(
            query, new { Id = id });
    }

    // El caso nuevo va al final de la lista de su cliente. El bloqueo FOR UPDATE de la
    // numeración evita que dos altas simultáneas reciban la misma posición.
    public async Task<long> CreateAsync(EmailEvaluationDataset entity)
    {
        const string insert = @"
            INSERT INTO email_evaluation_dataset (
                scenario, `from`, subject, content, client_id, `order`, deleted,
                created_at, updated_at, created_by, updated_by
            ) VALUES (
                @Scenario, @From, @Subject, @Content, @ClientId, @Order, 0,
                @CreatedAt, @UpdatedAt, @CreatedBy, @UpdatedBy
            )";

        using var connection = (MySqlConnection)_context.CreateConnection();
        await connection.OpenAsync();
        using var transaction = await connection.BeginTransactionAsync();

        entity.Order = await connection.ExecuteScalarAsync<int>(
            NextOrderQuery, new { entity.ClientId }, transaction);

        await connection.ExecuteAsync(insert, entity, transaction);
        var id = await connection.ExecuteScalarAsync<long>(
            "SELECT LAST_INSERT_ID()", transaction: transaction);

        await transaction.CommitAsync();
        return id;
    }

    // Si el caso cambia de cliente, pasa al final de la lista del nuevo cliente y la del
    // anterior se renumera para no dejar huecos.
    public async Task<bool> UpdateAsync(EmailEvaluationDataset entity)
    {
        const string query = @"
            UPDATE email_evaluation_dataset
            SET scenario = @Scenario,
                `from` = @From,
                subject = @Subject,
                content = @Content,
                client_id = @ClientId,
                updated_at = @UpdatedAt,
                updated_by = @UpdatedBy
            WHERE id = @Id AND deleted = 0";

        const string orderQuery = @"
            UPDATE email_evaluation_dataset
            SET `order` = @Order
            WHERE id = @Id";

        using var connection = (MySqlConnection)_context.CreateConnection();
        await connection.OpenAsync();
        using var transaction = await connection.BeginTransactionAsync();

        var previousClientId = await connection.QueryFirstOrDefaultAsync<int?>(
            @"SELECT client_id
              FROM email_evaluation_dataset
              WHERE id = @Id AND deleted = 0
              FOR UPDATE",
            new { entity.Id }, transaction);

        if (previousClientId is null)
        {
            await transaction.RollbackAsync();
            return false;
        }

        var clientChanged = previousClientId.Value != entity.ClientId;
        if (clientChanged)
        {
            entity.Order = await connection.ExecuteScalarAsync<int>(
                NextOrderQuery, new { entity.ClientId }, transaction);
        }

        var affectedRows = await connection.ExecuteAsync(query, entity, transaction);

        if (clientChanged)
        {
            await connection.ExecuteAsync(orderQuery, new { entity.Id, entity.Order }, transaction);
            await connection.ExecuteAsync(
                RenumberClientQuery, new { ClientId = previousClientId.Value }, transaction);
        }

        await transaction.CommitAsync();
        return affectedRows > 0;
    }

    // Borrado lógico y renumeración de la lista del cliente, en una sola transacción.
    public async Task<bool> DeleteAsync(long id, DateTime updatedAt, string? updatedBy)
    {
        const string query = @"
            UPDATE email_evaluation_dataset
            SET deleted = 1,
                updated_at = @UpdatedAt,
                updated_by = @UpdatedBy
            WHERE id = @Id AND deleted = 0";

        using var connection = (MySqlConnection)_context.CreateConnection();
        await connection.OpenAsync();
        using var transaction = await connection.BeginTransactionAsync();

        var clientId = await connection.QueryFirstOrDefaultAsync<int?>(
            @"SELECT client_id
              FROM email_evaluation_dataset
              WHERE id = @Id AND deleted = 0
              FOR UPDATE",
            new { Id = id }, transaction);

        if (clientId is null)
        {
            await transaction.RollbackAsync();
            return false;
        }

        var affectedRows = await connection.ExecuteAsync(
            query,
            new { Id = id, UpdatedAt = updatedAt, UpdatedBy = updatedBy },
            transaction);

        await connection.ExecuteAsync(
            RenumberClientQuery, new { ClientId = clientId.Value }, transaction);

        await transaction.CommitAsync();
        return affectedRows > 0;
    }

    // Asigna 1..N a los casos activos del cliente según `ids`. Devuelve false si la lista
    // no es exactamente el conjunto de casos activos del cliente (faltan, sobran o repiten).
    public async Task<bool> ReorderAsync(int clientId, IReadOnlyList<long> ids)
    {
        const string activeQuery = @"
            SELECT id
            FROM email_evaluation_dataset
            WHERE client_id = @ClientId AND deleted = 0
            FOR UPDATE";

        const string positionQuery = @"
            UPDATE email_evaluation_dataset
            SET `order` = @Order
            WHERE id = @Id AND client_id = @ClientId AND deleted = 0";

        using var connection = (MySqlConnection)_context.CreateConnection();
        await connection.OpenAsync();
        using var transaction = await connection.BeginTransactionAsync();

        var activeIds = (await connection.QueryAsync<long>(
            activeQuery, new { ClientId = clientId }, transaction)).ToHashSet();

        var isSameSet = new HashSet<long>(ids).Count == ids.Count
            && ids.Count == activeIds.Count
            && ids.All(activeIds.Contains);

        if (!isSameSet)
        {
            await transaction.RollbackAsync();
            return false;
        }

        for (var index = 0; index < ids.Count; index++)
        {
            await connection.ExecuteAsync(
                positionQuery,
                new { Id = ids[index], ClientId = clientId, Order = index + 1 },
                transaction);
        }

        await transaction.CommitAsync();
        return true;
    }
}
