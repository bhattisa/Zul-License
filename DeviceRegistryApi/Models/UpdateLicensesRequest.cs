using System;

namespace DeviceRegistryApi.Models
{
	public class UpdateLicensesRequest
	{
		public string Customer { get; set; } = string.Empty;
		public string App { get; set; } = string.Empty;
		public int TotalLicenses { get; set; }
	}
}


