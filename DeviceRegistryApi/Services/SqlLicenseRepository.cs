using System;
using System.Data;
using System.Threading.Tasks;
using System.Data.SqlTypes;
using Microsoft.Extensions.Logging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace DeviceRegistryApi.Services
{
	public class SqlLicenseRepository : ILicenseRepository
	{
		private readonly string _connectionString;
		private readonly ILogger<SqlLicenseRepository> _logger;

		public SqlLicenseRepository(IConfiguration configuration, ILogger<SqlLicenseRepository> logger)
		{
			_connectionString = configuration.GetConnectionString("DefaultConnection")
				?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
			_logger = logger;
		}

		public async Task<bool> RegisterDeviceAsync(string androidId, string? customer, string? app, DateTime requestDatetime, double? latitude, double? longitude)
		{
			if (string.IsNullOrWhiteSpace(androidId)) return false;

			try
			{
				await using var connection = new SqlConnection(_connectionString);
				await connection.OpenAsync();
				await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);

				var normalizedRequestDatetime = requestDatetime < SqlDateTime.MinValue.Value
					? DateTime.UtcNow
					: requestDatetime;

				// License gating based on Customers table (MUST run BEFORE any insert/update)
				if (string.IsNullOrWhiteSpace(customer) || string.IsNullOrWhiteSpace(app))
				{
					_logger.LogWarning("RegisterDeviceAsync: Missing customer or app for {AndroidId}", androidId);
					return false;
				}

				int? totalLicenses = null;
				await using (var licCmd = new SqlCommand("SELECT TOP 1 [TotalLicenses] FROM [customers] WITH (UPDLOCK, HOLDLOCK) WHERE UPPER(LTRIM(RTRIM([Customer]))) = UPPER(LTRIM(RTRIM(@Customer))) AND UPPER(LTRIM(RTRIM([App]))) = UPPER(LTRIM(RTRIM(@App)))", connection, transaction))
				{
					licCmd.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = customer });
					licCmd.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = app });
					var obj = await licCmd.ExecuteScalarAsync();
					if (obj != null && obj != DBNull.Value)
					{
						totalLicenses = Convert.ToInt32(obj);
					}
				}

				if (totalLicenses == null)
				{
					_logger.LogWarning("RegisterDeviceAsync: No customer/app policy found; denying registration for {AndroidId}", androidId);
					await transaction.RollbackAsync();
					return false;
				}

				int totalCount = 0;
				await using (var countCmd = new SqlCommand("SELECT COUNT(1) FROM [license] WITH (UPDLOCK, HOLDLOCK) WHERE UPPER(LTRIM(RTRIM([customer]))) = UPPER(LTRIM(RTRIM(@Customer))) AND UPPER(LTRIM(RTRIM([App]))) = UPPER(LTRIM(RTRIM(@App)))", connection, transaction))
				{
					countCmd.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = customer });
					countCmd.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = app });
					totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync());
				}

				// Deny if adding this registration would exceed the cap
				_logger.LogInformation("RegisterDeviceAsync: policy check for customer={Customer}, app={App}: Total={Total}, Limit={Limit}", customer, app, totalCount, totalLicenses);
				if (totalCount + 1 > totalLicenses)
				{
					_logger.LogInformation("RegisterDeviceAsync: License cap reached for customer={Customer}, app={App}. Total={Total}, Limit={Limit}. Inserting disabled row.", customer, app, totalCount, totalLicenses);
					try
					{
						await using (var insertDisabled = new SqlCommand("INSERT INTO [license] ([deviceId], [status], [customer], [App], [RequestDatetime], [Location]) VALUES (@AndroidId, 0, @Customer, @App, @RequestDatetime, CASE WHEN @Latitude IS NULL OR @Longitude IS NULL THEN NULL ELSE geography::Point(@Latitude, @Longitude, 4326) END)", connection, transaction))
						{
							insertDisabled.Parameters.Add(new SqlParameter("@AndroidId", SqlDbType.NVarChar) { Value = androidId });
							insertDisabled.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = (object?)customer ?? DBNull.Value });
							insertDisabled.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = (object?)app ?? DBNull.Value });
							insertDisabled.Parameters.Add(new SqlParameter("@RequestDatetime", SqlDbType.DateTime) { Value = normalizedRequestDatetime });
							insertDisabled.Parameters.Add(new SqlParameter("@Latitude", SqlDbType.Float) { Value = (object?)latitude ?? DBNull.Value });
							insertDisabled.Parameters.Add(new SqlParameter("@Longitude", SqlDbType.Float) { Value = (object?)longitude ?? DBNull.Value });
							var rows = await insertDisabled.ExecuteNonQueryAsync();
							if (rows > 0)
							{
								try
								{
									await UpdateActiveLicensesAsync(connection, transaction, customer!, app!, _logger);
								}
								catch (Exception ex)
								{
									_logger.LogWarning(ex, "RegisterDeviceAsync: Failed to update ActiveLicenses after disabled insert for {AndroidId}", androidId);
								}
								await transaction.CommitAsync();
								return false; // inserted but over limit
							}
						}
					}
					catch (Microsoft.Data.SqlClient.SqlException ex)
					{
						// If duplicate key (existing row for same device/customer/app), update it to disabled instead
						if (ex.Number == 2627 || ex.Number == 2601)
						{
							_logger.LogWarning(ex, "RegisterDeviceAsync: Duplicate row on disabled insert. Updating existing row to status=0 for {AndroidId}", androidId);
							await using (var updateDisabled = new SqlCommand("UPDATE [license] SET [status] = 0, [RequestDatetime] = @RequestDatetime, [Location] = CASE WHEN @Latitude IS NULL OR @Longitude IS NULL THEN NULL ELSE geography::Point(@Latitude, @Longitude, 4326) END WHERE [deviceId] = @AndroidId AND UPPER(LTRIM(RTRIM([customer]))) = UPPER(LTRIM(RTRIM(@Customer))) AND UPPER(LTRIM(RTRIM([App]))) = UPPER(LTRIM(RTRIM(@App)))", connection, transaction))
							{
								updateDisabled.Parameters.Add(new SqlParameter("@AndroidId", SqlDbType.NVarChar) { Value = androidId });
								updateDisabled.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = (object?)customer ?? DBNull.Value });
								updateDisabled.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = (object?)app ?? DBNull.Value });
								updateDisabled.Parameters.Add(new SqlParameter("@RequestDatetime", SqlDbType.DateTime) { Value = normalizedRequestDatetime });
								updateDisabled.Parameters.Add(new SqlParameter("@Latitude", SqlDbType.Float) { Value = (object?)latitude ?? DBNull.Value });
								updateDisabled.Parameters.Add(new SqlParameter("@Longitude", SqlDbType.Float) { Value = (object?)longitude ?? DBNull.Value });
								var upd = await updateDisabled.ExecuteNonQueryAsync();
								if (upd > 0)
								{
									try
									{
										await UpdateActiveLicensesAsync(connection, transaction, customer!, app!, _logger);
									}
									catch (Exception ex2)
									{
										_logger.LogWarning(ex2, "RegisterDeviceAsync: Failed to update ActiveLicenses after disabled update for {AndroidId}", androidId);
									}
									await transaction.CommitAsync();
									return false;
								}
							}
						}
						_logger.LogError(ex, "RegisterDeviceAsync: Failed to insert/update disabled row for {AndroidId}", androidId);
					}
					await transaction.RollbackAsync();
					return false;
				}

				// After gating: keep prior rule
				// If a row with same customer already exists → insert a new row (no update)
				await using (var existsCmd = new SqlCommand("SELECT TOP 1 1 FROM [license] WITH (UPDLOCK, HOLDLOCK) WHERE [customer] = @Customer", connection, transaction))
				{
					existsCmd.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = (object?)customer ?? DBNull.Value });
					var exists = await existsCmd.ExecuteScalarAsync();
					if (exists != null)
					{
						_logger.LogInformation("RegisterDeviceAsync: customer exists, inserting new row for {AndroidId}", androidId);
						await using (var insertCmd = new SqlCommand("INSERT INTO [license] ([deviceId], [status], [customer], [App], [RequestDatetime], [Location]) VALUES (@AndroidId, 1, @Customer, @App, @RequestDatetime, CASE WHEN @Latitude IS NULL OR @Longitude IS NULL THEN NULL ELSE geography::Point(@Latitude, @Longitude, 4326) END)", connection, transaction))
						{
							insertCmd.Parameters.Add(new SqlParameter("@AndroidId", SqlDbType.NVarChar) { Value = androidId });
							insertCmd.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = (object?)customer ?? DBNull.Value });
							insertCmd.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = (object?)app ?? DBNull.Value });
							insertCmd.Parameters.Add(new SqlParameter("@RequestDatetime", SqlDbType.DateTime) { Value = normalizedRequestDatetime });
							insertCmd.Parameters.Add(new SqlParameter("@Latitude", SqlDbType.Float) { Value = (object?)latitude ?? DBNull.Value });
							insertCmd.Parameters.Add(new SqlParameter("@Longitude", SqlDbType.Float) { Value = (object?)longitude ?? DBNull.Value });
						var rowsInserted = await insertCmd.ExecuteNonQueryAsync();
						_logger.LogInformation("RegisterDeviceAsync: INSERT (due to customer match) affected {Rows} row(s) for {AndroidId}", rowsInserted, androidId);
							if (rowsInserted > 0)
							{
								try
								{
									await UpdateActiveLicensesAsync(connection, transaction, customer!, app!, _logger);
								}
								catch (Exception ex)
								{
									_logger.LogWarning(ex, "RegisterDeviceAsync: Failed to update ActiveLicenses after insert for {AndroidId}", androidId);
								}
								await transaction.CommitAsync();
								return true;
							}
						}
					}
				}

				_logger.LogInformation("RegisterDeviceAsync: attempting UPDATE for {AndroidId}", androidId);
				// Otherwise, try to update by deviceId, then insert
				int updated = 0;
				try
				{
				await using (var updateCmd = new SqlCommand("UPDATE [license] SET [status] = 1, [customer] = @Customer, [App] = @App, [RequestDatetime] = @RequestDatetime, [Location] = CASE WHEN @Latitude IS NULL OR @Longitude IS NULL THEN NULL ELSE geography::Point(@Latitude, @Longitude, 4326) END WHERE [deviceId] = @AndroidId", connection, transaction))
					{
						updateCmd.Parameters.Add(new SqlParameter("@AndroidId", SqlDbType.NVarChar) { Value = androidId });
						updateCmd.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = (object?)customer ?? DBNull.Value });
						updateCmd.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = (object?)app ?? DBNull.Value });
						updateCmd.Parameters.Add(new SqlParameter("@RequestDatetime", SqlDbType.DateTime) { Value = normalizedRequestDatetime });
						updateCmd.Parameters.Add(new SqlParameter("@Latitude", SqlDbType.Float) { Value = (object?)latitude ?? DBNull.Value });
						updateCmd.Parameters.Add(new SqlParameter("@Longitude", SqlDbType.Float) { Value = (object?)longitude ?? DBNull.Value });
						updated = await updateCmd.ExecuteNonQueryAsync();
						_logger.LogInformation("RegisterDeviceAsync: UPDATE affected {Rows} row(s) for {AndroidId}", updated, androidId);
					}
				}
				catch (Microsoft.Data.SqlClient.SqlException ex)
				{
					_logger.LogWarning(ex, "RegisterDeviceAsync: UPDATE failed for {AndroidId}", androidId);
				}

				if (updated > 0)
				{
					try
					{
						await UpdateActiveLicensesAsync(connection, transaction, customer!, app!, _logger);
					}
					catch (Exception ex)
					{
						_logger.LogWarning(ex, "RegisterDeviceAsync: Failed to update ActiveLicenses after update for {AndroidId}", androidId);
					}
					await transaction.CommitAsync();
					return true;
				}

				_logger.LogInformation("RegisterDeviceAsync: attempting INSERT for {AndroidId}", androidId);
				// If no row updated, insert a new one
				try
				{
				await using (var insertCmd = new SqlCommand("INSERT INTO [license] ([deviceId], [status], [customer], [App], [RequestDatetime], [Location]) VALUES (@AndroidId, 1, @Customer, @App, @RequestDatetime, CASE WHEN @Latitude IS NULL OR @Longitude IS NULL THEN NULL ELSE geography::Point(@Latitude, @Longitude, 4326) END)", connection, transaction))
					{
						insertCmd.Parameters.Add(new SqlParameter("@AndroidId", SqlDbType.NVarChar) { Value = androidId });
						insertCmd.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = (object?)customer ?? DBNull.Value });
						insertCmd.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = (object?)app ?? DBNull.Value });
						insertCmd.Parameters.Add(new SqlParameter("@RequestDatetime", SqlDbType.DateTime) { Value = normalizedRequestDatetime });
						insertCmd.Parameters.Add(new SqlParameter("@Latitude", SqlDbType.Float) { Value = (object?)latitude ?? DBNull.Value });
						insertCmd.Parameters.Add(new SqlParameter("@Longitude", SqlDbType.Float) { Value = (object?)longitude ?? DBNull.Value });
						var rows = await insertCmd.ExecuteNonQueryAsync();
						_logger.LogInformation("RegisterDeviceAsync: INSERT affected {Rows} row(s) for {AndroidId}", rows, androidId);
						if (rows > 0)
						{
							try
							{
								await UpdateActiveLicensesAsync(connection, transaction, customer!, app!, _logger);
							}
							catch (Exception ex)
							{
								_logger.LogWarning(ex, "RegisterDeviceAsync: Failed to update ActiveLicenses after insert for {AndroidId}", androidId);
							}
							await transaction.CommitAsync();
							return true;
						}
					}
				}
				catch (Microsoft.Data.SqlClient.SqlException ex)
				{
					_logger.LogError(ex, "RegisterDeviceAsync: INSERT failed for {AndroidId}", androidId);
				}

				await transaction.RollbackAsync();
				return false;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Failed to register device {AndroidId}", androidId);
				return false;
			}
		}

		private static async Task UpdateActiveLicensesAsync(SqlConnection connection, SqlTransaction transaction, string customer, string app, ILogger logger)
		{
			await using var updateActive = new SqlCommand(
				"UPDATE [customers] SET [ActiveLicenses] = (SELECT COUNT(1) FROM [license] WHERE UPPER(LTRIM(RTRIM([customer]))) = UPPER(LTRIM(RTRIM(@Customer))) AND UPPER(LTRIM(RTRIM([App]))) = UPPER(LTRIM(RTRIM(@App))) AND [status] = 1) WHERE UPPER(LTRIM(RTRIM([Customer]))) = UPPER(LTRIM(RTRIM(@Customer))) AND UPPER(LTRIM(RTRIM([App]))) = UPPER(LTRIM(RTRIM(@App)))",
				connection,
				transaction);
			updateActive.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = customer });
			updateActive.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = app });
			var affected = await updateActive.ExecuteNonQueryAsync();
			logger.LogInformation("UpdateActiveLicensesAsync: Updated customers.ActiveLicenses for customer={Customer}, app={App}. Rows={Rows}", customer, app, affected);
		}

		public async Task<bool> IsRegisteredAsync(string androidId)
		{
			if (string.IsNullOrWhiteSpace(androidId)) return false;

			try
			{
				await using var connection = new SqlConnection(_connectionString);
				await connection.OpenAsync();
				await using var cmd = new SqlCommand("SELECT TOP 1 [status] FROM [license] WHERE [deviceId] = @AndroidId", connection);
				cmd.Parameters.Add(new SqlParameter("@AndroidId", SqlDbType.NVarChar) { Value = androidId });
				var result = await cmd.ExecuteScalarAsync();
				return result != null && result != DBNull.Value && Convert.ToBoolean(result);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Failed to check registration for device {AndroidId}", androidId);
				return false;
			}
		}

		public async Task<bool> UpdateTotalLicensesAsync(string customer, string app, int totalLicenses)
		{
			if (string.IsNullOrWhiteSpace(customer) || string.IsNullOrWhiteSpace(app) || totalLicenses < 0) return false;
			try
			{
				await using var connection = new SqlConnection(_connectionString);
				await connection.OpenAsync();
				await using var cmd = new SqlCommand("UPDATE [customers] SET [TotalLicenses] = @TotalLicenses WHERE UPPER(LTRIM(RTRIM([Customer]))) = UPPER(LTRIM(RTRIM(@Customer))) AND UPPER(LTRIM(RTRIM([App]))) = UPPER(LTRIM(RTRIM(@App)))", connection);
				cmd.Parameters.Add(new SqlParameter("@TotalLicenses", SqlDbType.Int) { Value = totalLicenses });
				cmd.Parameters.Add(new SqlParameter("@Customer", SqlDbType.NVarChar, 50) { Value = customer });
				cmd.Parameters.Add(new SqlParameter("@App", SqlDbType.NVarChar, 50) { Value = app });
				var rows = await cmd.ExecuteNonQueryAsync();
				return rows > 0;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Failed to update TotalLicenses for customer={Customer}, app={App}", customer, app);
				return false;
			}
		}
	}
}


