using MailKit.Net.Smtp;
using MimeKit;
using Microsoft.Extensions.Configuration;

namespace TransportApi.Services
{
    public class EmailService : IEmailService 
    {
        private readonly IConfiguration _config;

        public EmailService(IConfiguration config)
        {
            _config = config;
        }

        public async Task SendResetPasswordEmail(string email, string resetLink)
        {
            var fromAddress = _config["EMAIL_FROM"] ?? throw new InvalidOperationException("Missing EMAIL_FROM configuration.");
            var userName = _config["EMAIL_USERNAME"] ?? throw new InvalidOperationException("Missing EMAIL_USERNAME configuration.");
            var password = _config["EMAIL_PASSWORD"] ?? throw new InvalidOperationException("Missing EMAIL_PASSWORD configuration.");

            // Adres serwera z konfiguracji (.env: APP_BASE_URL), zamiast adresu emulatora na sztywno.
            // 10.0.2.2 zostaje tylko jako wartość domyślna dla emulatora Androida.
            var baseUrl = (_config["APP_BASE_URL"] ?? "http://10.0.2.2:5194").TrimEnd('/');
            var resetUrl = $"{baseUrl}/GoToApp.html?token={Uri.EscapeDataString(resetLink)}";

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("SRTEV", fromAddress));
            message.To.Add(new MailboxAddress("", email));
            message.Subject = "Password Reset";

            var builder = new BodyBuilder
            {
                HtmlBody = $"<h1>Password Reset Request</h1>" +
                           $"<p>Click the link below to change your password:</p>" +
                          $"<a href='{resetUrl}' style='padding: 10px 20px; background-color: #007bff; color: white; text-decoration: none; border-radius: 5px;'>Reset Password</a>"+
                          $"<p>The link is valid for 15 minutes.</p>" +
                          $"<p>If you did not request a password reset, please ignore this email.</p>"
            };
            message.Body = builder.ToMessageBody();

            using (var client = new SmtpClient())
            {
                try
                {
                    await client.ConnectAsync(_config["EMAIL_HOST"], 587, MailKit.Security.SecureSocketOptions.StartTls);
                    await client.AuthenticateAsync(userName, password);
                    await client.SendAsync(message);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error sending email: {ex.Message}");
                    throw new Exception($"SMTP error: {ex.Message}", ex);
                }
                finally
                {
                    await client.DisconnectAsync(true);  }}}

        public async Task SendReportReplyEmail(string email, string subject, string messageText)
        {
            var fromAddress = _config["EMAIL_FROM"] ?? throw new InvalidOperationException("Missing EMAIL_FROM configuration.");
            var userName = _config["EMAIL_USERNAME"] ?? throw new InvalidOperationException("Missing EMAIL_USERNAME configuration.");
            var password = _config["EMAIL_PASSWORD"] ?? throw new InvalidOperationException("Missing EMAIL_PASSWORD configuration.");

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("SRTEV", fromAddress));
            message.To.Add(new MailboxAddress("", email));
            message.Subject = subject;

            var builder = new BodyBuilder
            {
                TextBody = messageText
            };
            message.Body = builder.ToMessageBody();

            using (var client = new SmtpClient())
            {
                try
                {

                    client.ServerCertificateValidationCallback = (s, c, h, e) => true;
                    
                    await client.ConnectAsync(_config["EMAIL_HOST"], 587, MailKit.Security.SecureSocketOptions.StartTls);
                    await client.AuthenticateAsync(userName, password);
                    await client.SendAsync(message);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error sending report reply email: {ex.Message}");
                    throw new Exception($"SMTP error while replying to report: {ex.Message}", ex);
                }
                finally
                {
                    await client.DisconnectAsync(true);
                }
            }
        }
    }
}