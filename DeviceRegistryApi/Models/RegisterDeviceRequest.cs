using System;

namespace DeviceRegistryApi.Models
{
	public class RegisterDeviceRequest
	{
		public string AndroidId { get; set; } = string.Empty;
		public string? Customer { get; set; }
		public string? App { get; set; }
		public DateTime RequestDatetime { get; set; }
			public double? Latitude { get; set; }
			public double? Longitude { get; set; }
	}
}


