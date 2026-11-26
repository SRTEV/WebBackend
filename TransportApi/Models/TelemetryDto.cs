namespace TransportApi.Models
{
    public class TelemetryDto
    {
        public string QrCode { get; set; } = string.Empty;
        public double Battery { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Speed { get; set; }
        // Stan blokady zgłaszany przez pojazd (potwierdzenie polecenia blokady)
        public bool Locked { get; set; }
    }
}