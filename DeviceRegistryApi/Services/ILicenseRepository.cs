using System;
using System.Threading.Tasks;

namespace DeviceRegistryApi.Services
{
	public interface ILicenseRepository
	{
		Task<bool> RegisterDeviceAsync(string androidId, string? customer, string? app, DateTime requestDatetime, double? latitude, double? longitude);
		Task<bool> IsRegisteredAsync(string androidId);
		Task<bool> UpdateTotalLicensesAsync(string customer, string app, int totalLicenses);
	}
}


