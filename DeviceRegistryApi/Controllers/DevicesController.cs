using System.Threading.Tasks;
using DeviceRegistryApi.Models;
using Microsoft.Extensions.Logging;
using DeviceRegistryApi.Services;
using Microsoft.AspNetCore.Mvc;

namespace DeviceRegistryApi.Controllers
{
	[ApiController]
	[Route("api/[controller]")]
	public class DevicesController : ControllerBase
	{
		private readonly ILicenseRepository _repository;
		private readonly ILogger<DevicesController> _logger;

		public DevicesController(ILicenseRepository repository, ILogger<DevicesController> logger)
		{
			_repository = repository;
			_logger = logger;
		}


		[HttpPost("RegisterDevice")]
		public async Task<ActionResult<bool>> RegisterDevice([FromBody] RegisterDeviceRequest request)
		{
			_logger.LogInformation("RegisterDevice called: AndroidId={AndroidId}, Customer={Customer}, App={App}, RequestDatetime={RequestDatetime}, Latitude={Latitude}, Longitude={Longitude}", request.AndroidId, request.Customer, request.App, request.RequestDatetime, request.Latitude, request.Longitude);
			var result = await _repository.RegisterDeviceAsync(request.AndroidId, request.Customer, request.App, request.RequestDatetime, request.Latitude, request.Longitude);
			_logger.LogInformation("RegisterDevice result for {AndroidId}: {Result}", request.AndroidId, result);
			return Ok(result);
		}

		[HttpGet("IsRegistered/{androidId}")]
		public async Task<ActionResult<bool>> IsRegistered(string androidId)
		{
			_logger.LogInformation("IsRegistered called for {AndroidId}", androidId);
			var result = await _repository.IsRegisteredAsync(androidId);
			_logger.LogInformation("IsRegistered result for {AndroidId}: {Result}", androidId, result);
			return Ok(result);
		}
	}
}


