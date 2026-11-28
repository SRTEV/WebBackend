using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransportApi.Models;
using TransportApi.Dto;
using Microsoft.AspNetCore.Authorization;
using System.Text.Json;
using TransportApi.Services;
namespace TransportApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class VehicleController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly DeviceKeyService _deviceKeys;
        private readonly LockConfirmationService _lockConfirmations;
        private readonly ILogger<VehicleController> _logger;

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        public VehicleController(AppDbContext context, DeviceKeyService deviceKeys, LockConfirmationService lockConfirmations, ILogger<VehicleController> logger)
        {
            _context = context;
            _deviceKeys = deviceKeys;
            _lockConfirmations = lockConfirmations;
            _logger = logger;
        }


        // GET: api/Vehicle
        [HttpGet]
        public async Task<ActionResult<IEnumerable<Vehicle>>> GetVehicle()
        {
            var vehicles = await _context.Vehicles
                .Include(v => v.VehicleType) 
                .Include(v => v.VehicleStatus)
                .Where(v => v.Deleted == null || v.Deleted == false)
                .ToListAsync();

            return Ok(vehicles);
        }


        // GET: api/Vehicle/5
        [HttpGet("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<Vehicle>> GetVehicle(int id)
        {
            var vehicle = await _context.Vehicles.FindAsync(id);

            if (vehicle == null || vehicle.Deleted == true)
            {
                return NotFound();
            }

            return Ok(vehicle);
        }

        // POST: api/Vehicle
        // Po utworzeniu pojazdu generowany jest klucz urządzenia. Klucz zwracany jest JEDNORAZOWO w tej odpowiedzi
        // (w bazie zostaje tylko jego skrót), administrator wgrywa go do urządzenia.
        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult> PostVehicle(Vehicle vehicle)
        {
            vehicle.VehicleType = null;
            vehicle.VehicleStatus = null;
            vehicle.DeviceKeyHash = null;
            vehicle.KeyVersion = 0;

            _context.Vehicles.Add(vehicle);
            await _context.SaveChangesAsync();

            var key = _deviceKeys.IssueKey(vehicle);
            await _context.SaveChangesAsync();

            return CreatedAtAction(nameof(GetVehicle), new { id = vehicle.Id }, new
            {
                vehicle,
                keyVersion = vehicle.KeyVersion,
                deviceKey = Convert.ToBase64String(key)
            });
        }

        // PUT: api/Vehicle/5
        // Aktualizowane są tylko pola edytowane w panelu administratora. Pozostałe pola (m.in. Last_activity, In_Zone,
        // skrót i wersja klucza urządzenia) nie są nadpisywane wartościami domyślnymi z formularza.
        [HttpPut("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> PutVehicle(int id, Vehicle vehicle)
        {
            if (id != vehicle.Id)
            {
                return BadRequest("ID mismatch");
            }

            var existing = await _context.Vehicles
                .FirstOrDefaultAsync(v => v.Id == id && (v.Deleted == null || v.Deleted == false));
            if (existing == null)
            {
                return NotFound();
            }

            existing.Model = vehicle.Model;
            existing.QrCode = vehicle.QrCode;
            existing.VehicleTypeId = vehicle.VehicleTypeId;
            existing.VehicleStatusId = vehicle.VehicleStatusId;
            existing.BatteryLevel = vehicle.BatteryLevel;
            existing.PositionX = vehicle.PositionX;
            existing.PositionY = vehicle.PositionY;

            await _context.SaveChangesAsync();

            return NoContent();
        }

        // DELETE: api/Vehicle/5
        [HttpDelete("{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteVehicle(int id)
        {
            var vehicle = await _context.Vehicles.FindAsync(id);
            if (vehicle == null || vehicle.Deleted == true)
            {
                return NotFound();
            }

            vehicle.Deleted = true;
            
            _context.Entry(vehicle).State = EntityState.Modified;
            await _context.SaveChangesAsync();

            return NoContent();
        }
        
[HttpGet("scan/{QrCode}")]
[Authorize]
public async Task<ActionResult<Vehicle>> ScanVehicle(string QrCode)
{
    var vehicle = await _context.Vehicles
        .Include(v => v.VehicleStatus) 
        .Include(v => v.VehicleType)   
        .FirstOrDefaultAsync(v => v.QrCode == QrCode && (v.Deleted == null || v.Deleted == false));

    if (vehicle == null)
    {
        return NotFound();
    }

    return Ok(vehicle);
}


[HttpPut("inremont/{vehicleId}")]
[Authorize(Roles = "Repairman")]
public async Task<ActionResult<Vehicle>> InRemont(int vehicleId)
{
    var vehicle = await _context.Vehicles .FirstOrDefaultAsync(v => v.Id == vehicleId && (v.Deleted == null || v.Deleted == false));

    if (vehicle == null)
    {
        return NotFound("Vehicle not found.");
    }
    if (vehicle.VehicleStatusId == 4)
    {
        return BadRequest("Vehicle is already in repair.");
    }

    vehicle.VehicleStatusId = 4;
    vehicle.LastActivity = DateTime.UtcNow;

    await _context.SaveChangesAsync();


    return Ok("Vehicle status updated to 'In Repair'.   ");
}


[HttpPut("endremont/{vehicleId}")]
[Authorize(Roles = "Repairman")]
public async Task<ActionResult<Vehicle>> EndRemont(int vehicleId)
{
    var vehicle = await _context.Vehicles
        .FirstOrDefaultAsync(v => v.Id == vehicleId && (v.Deleted == null || v.Deleted == false));

    if (vehicle == null)
    {
        return NotFound("Vehicle not found.");
    }
    if (vehicle.VehicleStatusId != 4)
    {
        return BadRequest("Vehicle is not in repair.");
    }

    vehicle.VehicleStatusId = 1;
    vehicle.LastActivity = DateTime.UtcNow;

    await _context.SaveChangesAsync();



    return Ok("Vehicle status updated to 'Available'.   ");
}



        // POST: api/Vehicle/device-key/5
        // Wygenerowanie nowego klucza urządzenia (np. utracony lub skompromitowany klucz).
        // Nowa wersja klucza natychmiast unieważnia poprzedni. Klucz zwracany jest jednorazowo.
        [HttpPost("device-key/{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> IssueDeviceKey(int id)
        {
            var vehicle = await _context.Vehicles
                .FirstOrDefaultAsync(v => v.Id == id && (v.Deleted == null || v.Deleted == false));
            if (vehicle == null)
            {
                return NotFound("Vehicle not found.");
            }

            var key = _deviceKeys.IssueKey(vehicle);
            await _context.SaveChangesAsync();

            _logger.LogInformation("Device key version {Version} issued for vehicle {VehicleId}.", vehicle.KeyVersion, vehicle.Id);

            return Ok(new
            {
                vehicleId = vehicle.Id,
                qrCode = vehicle.QrCode,
                keyVersion = vehicle.KeyVersion,
                deviceKey = Convert.ToBase64String(key)
            });
        }

        // DELETE: api/Vehicle/device-key/5
        // Odłączenie urządzenia: po usunięciu skrótu klucza telemetria pojazdu jest odrzucana (401).
        [HttpDelete("device-key/{id}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> RevokeDeviceKey(int id)
        {
            var vehicle = await _context.Vehicles
                .FirstOrDefaultAsync(v => v.Id == id && (v.Deleted == null || v.Deleted == false));
            if (vehicle == null)
            {
                return NotFound("Vehicle not found.");
            }

            vehicle.DeviceKeyHash = null;
            await _context.SaveChangesAsync();

            _logger.LogInformation("Device key revoked for vehicle {VehicleId}.", vehicle.Id);

            return NoContent();
        }

        // POST: api/Vehicle/telemetry
        // Telemetria przyjmowana jest tylko od zarejestrowanego urządzenia: nagłówek X-Signature musi zawierać
        // HMAC-SHA256 treści żądania obliczony kluczem tego pojazdu. Odpowiedź jest podpisana tym samym kluczem
        // (X-Server-Signature), dzięki czemu urządzenie weryfikuje, że odpowiada prawdziwy serwer.
        [HttpPost("telemetry")]
        public async Task<IActionResult> UpdateTelemetry()
        {
            // Podpis liczony jest z dokładnych bajtów treści, dlatego treść jest odczytywana ręcznie (bez [FromBody])
            byte[] body;
            using (var buffer = new MemoryStream())
            {
                await Request.Body.CopyToAsync(buffer);
                body = buffer.ToArray();
            }

            TelemetryDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<TelemetryDto>(body, WebJson);
            }
            catch (JsonException)
            {
                return BadRequest("Invalid telemetry payload.");
            }

            if (dto == null || string.IsNullOrWhiteSpace(dto.QrCode))
            {
                return BadRequest("Invalid telemetry payload.");
            }

            var vehicle = await _context.Vehicles
                .FirstOrDefaultAsync(v => v.QrCode == dto.QrCode && (v.Deleted == null || v.Deleted == false));

            if (vehicle == null) return NotFound("Vehicle not found");

            var key = _deviceKeys.GetActiveKey(vehicle);
            if (key == null)
            {
                _logger.LogWarning("Telemetry rejected for vehicle {VehicleId}: device is not registered.", vehicle.Id);
                return Unauthorized(new { message = "Device is not registered." });
            }

            if (!DeviceKeyService.Verify(key, body, Request.Headers[DeviceKeyService.SignatureHeader]))
            {
                _logger.LogWarning("Telemetry rejected for vehicle {VehicleId}: invalid device signature.", vehicle.Id);
                return Unauthorized(new { message = "Invalid device signature." });
            }

            _lockConfirmations.ReportState(vehicle.Id, dto.Locked);

            vehicle.BatteryLevel = (sbyte)dto.Battery;
            vehicle.PositionX = (decimal)dto.X;
            vehicle.PositionY = (decimal)dto.Y;
            vehicle.LastActivity = DateTime.UtcNow;

            // Potwierdzenie blokady: aktualizacja stanu pojazdu bez punktu trasy (pojazd nie jedzie)
            if (dto.Locked)
            {
                await _context.SaveChangesAsync();
                return SignedJson(key, new { message = "Lock state received" });
            }

            var activeRental = await _context.Rentals
                .Where(r => r.VehicleId == vehicle.Id && r.EndTime == null)
                .OrderByDescending(r => r.StartTime)
                .FirstOrDefaultAsync();

            // ERD: Route_History.Rental_ID NOT NULL — punkt trasy zapisujemy tylko w trakcie wypożyczenia.
            // Bez wypożyczenia aktualizowana jest tylko pozycja i bateria pojazdu (wyżej).
            if (activeRental != null)
            {
                _context.RouteHistories.Add(new RouteHistory
                {
                    VehicleId = vehicle.Id,
                    PositionX = (decimal)dto.X,
                    PositionY = (decimal)dto.Y,
                    BatteryLevel = (sbyte)dto.Battery,
                    Speed = (decimal)dto.Speed,
                    RentalId = activeRental.Id,
                    RecordedAt = DateTime.UtcNow
                });
            }

            await _context.SaveChangesAsync();

            return SignedJson(key, new { message = "Telemetry updated successfully" });
        }

        // Odpowiedź JSON podpisana kluczem urządzenia (podpis z dokładnych bajtów wysyłanej treści)
        private IActionResult SignedJson(byte[] key, object payload)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, WebJson);
            Response.Headers[DeviceKeyService.ServerSignatureHeader] = DeviceKeyService.Sign(key, bytes);
            return new FileContentResult(bytes, "application/json");
        }

        private bool VehicleExists(int id)
        {
            return _context.Vehicles.Any(e => e.Id == id && (e.Deleted == null || e.Deleted == false));
        }
    }
}