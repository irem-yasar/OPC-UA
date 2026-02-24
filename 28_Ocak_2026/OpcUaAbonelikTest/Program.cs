using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Authorization; 
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using System.IdentityModel.Tokens.Jwt;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5000");

string connString = "Host=localhost;Database=WiserSenseDb;Username=postgres;Password=YOUR_PASSWORD";
string secretKey = "WiserSense_Cok_Gizli_Siber_Guvenlik_Anahtari_2026";

builder.Services.AddCors(opt => opt.AddPolicy("AllowAll", p => 
    p.WithOrigins("http://127.0.0.1:5500", "http://localhost:5500", "http://127.0.0.1:5000", "http://localhost:5000")
     .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

builder.Services.AddSignalR();
builder.Services.AddSingleton<OpcSessionPool>(); 

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(opt => {
    opt.TokenValidationParameters = new TokenValidationParameters {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(secretKey)),
        ValidateIssuer = false, ValidateAudience = false
    };
    opt.Events = new JwtBearerEvents {
        OnMessageReceived = context => {
            var accessToken = context.Request.Query["access_token"];
            if (!string.IsNullOrEmpty(accessToken) && context.Request.Path.StartsWithSegments("/opcHub"))
                context.Token = accessToken;
            return Task.CompletedTask;
        }
    };
});

builder.Services.AddAuthorization();
var app = builder.Build();

app.UseCors("AllowAll");
app.UseAuthentication();
app.UseAuthorization();

app.MapPost("/auth/login", async (LoginModel model) => {
    using var conn = new NpgsqlConnection(connString);
    await conn.OpenAsync();
    var query = @"SELECT u.""PasswordHash"", d.""DeviceCode"", u.""Id"" 
                  FROM ""Users"" u LEFT JOIN ""Devices"" d ON u.""Id"" = d.""AppUserId"" 
                  WHERE u.""Username"" = @u";
    using var cmd = new NpgsqlCommand(query, conn);
    cmd.Parameters.AddWithValue("u", model.Username);
    string dbHash = "";
    int userIdFromDb = 0;
    var devices = new List<string>();
    using (var reader = await cmd.ExecuteReaderAsync()) {
        while (await reader.ReadAsync()) {
            dbHash = reader.GetString(0);
            if (!reader.IsDBNull(1)) devices.Add(reader.GetString(1));
            userIdFromDb = reader.GetInt32(2);
        }
    }
    if (!string.IsNullOrEmpty(dbHash) && BCrypt.Net.BCrypt.Verify(model.Password, dbHash)) {
        var key = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(secretKey));
        var creds = new SigningCredentials(key, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);
        var claims = new List<Claim> { 
            new Claim(ClaimTypes.Name, model.Username),
            new Claim("UserId", userIdFromDb.ToString()) 
        };
        foreach(var device in devices) claims.Add(new Claim("device", device));
        var token = new JwtSecurityToken(claims: claims, expires: DateTime.Now.AddDays(1), signingCredentials: creds);
        return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(token), devices = devices });
    }
    return Results.Unauthorized();
});

app.MapHub<OpcHub>("/opcHub");
app.Run();

public record LoginModel(string Username, string Password);

public class OpcSessionPool {
    private readonly Dictionary<string, OpcSubscriptionManager> _userSessions = new();
    private readonly IHubContext<OpcHub> _hub;
    public OpcSessionPool(IHubContext<OpcHub> hub) => _hub = hub;

    public async Task<OpcSubscriptionManager> GetOrCreateManager(string userId, string userName) {
        if (_userSessions.TryGetValue(userId, out var manager)) return manager;
        var newManager = new OpcSubscriptionManager(_hub);
        await newManager.InitializeAsync(userName); 
        _userSessions[userId] = newManager;
        return newManager;
    }
}

public class OpcHub : Hub {
    private readonly OpcSessionPool _sessionPool;
    public OpcHub(OpcSessionPool sessionPool) => _sessionPool = sessionPool;

    [Authorize]
    public async Task SubscribeToDevice(string deviceCode) {
        var userId = Context.User?.FindFirst("UserId")?.Value;
        var userName = Context.User?.Identity?.Name;
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(userName)) return;

        var userDevices = Context.User?.FindAll("device").Select(c => c.Value);
        if (userDevices == null || !userDevices.Contains(deviceCode)) {
            Console.WriteLine($"🚫 [BOLA ENGEL] {userName} yetkisiz cihaza abone olmaya çalıştı!");
            throw new HubException("Bu cihaza erişim yetkiniz yok.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, deviceCode);
        var userManager = await _sessionPool.GetOrCreateManager(userId, userName);
        await userManager.EnsureDeviceSubscribed(deviceCode, userId);
    }

    [Authorize]
    public async Task UnsubscribeFromDevice(string deviceCode) {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, deviceCode);
        Console.WriteLine($"🔌 İzleme Durduruldu: {deviceCode}");
    }
}

public class OpcSubscriptionManager {
    private readonly IHubContext<OpcHub> _hub;
    private Session? _session;
    private Subscription? _subscription;
    private int _nsIndex; 
    private readonly Dictionary<string, bool> _activeDevices = new();
    private readonly string _dbConn = "Host=localhost;Database=WiserSenseDb;Username=postgres;Password=YOUR_PASSWORD";

    public OpcSubscriptionManager(IHubContext<OpcHub> hub) => _hub = hub;

    public async Task InitializeAsync(string username) {
        try {
            string opcPassword = "";
            using (var conn = new NpgsqlConnection(_dbConn)) {
                await conn.OpenAsync();
                using var cmd = new NpgsqlCommand("SELECT \"PasswordHash\" FROM \"Users\" WHERE \"Username\" = @u", conn);
                cmd.Parameters.AddWithValue("u", username);
                opcPassword = (string)await cmd.ExecuteScalarAsync();
            }

            var config = CreateConfig();
            await config.ValidateAsync(ApplicationType.Client);
            var endpoint = new ConfiguredEndpoint(null, CoreClientUtils.SelectEndpoint(config, "opc.tcp://127.0.0.1:4840", false), EndpointConfiguration.Create(config));
            _session = await Session.Create(config, endpoint, true, $"Session_{username}", 60000, 
                new UserIdentity(username, Encoding.UTF8.GetBytes(opcPassword)), null);
            
            _nsIndex = _session.NamespaceUris.GetIndex("http://wisersense.io");
            if (_nsIndex < 0) _nsIndex = 2; 

            _subscription = new Subscription(_session.DefaultSubscription) { PublishingInterval = 500 };
            _session.AddSubscription(_subscription);
            await _subscription.CreateAsync();
            Console.WriteLine($"✅ OPC UA: {username} adına oturum açıldı.");
        } catch (Exception ex) { Console.WriteLine($"❌ OPC Hatası ({username}): {ex.Message}"); }
    }

    public async Task EnsureDeviceSubscribed(string deviceCode, string userId) {
        string trackingKey = $"{userId}_{deviceCode}";
        if (_activeDevices.ContainsKey(trackingKey) || _subscription == null) return;

        string[] metrics = { 
        "RPM", "Temperature", "HealthScore", 
        "XAxisAccelerationRMS", "YAxisAccelerationRMS", "ZAxisAccelerationRMS", "MaxAccelerationRMS",
        "XAxisVelocityRMS", "YAxisVelocityRMS", "ZAxisVelocityRMS", "MaxVelocityRMS", "MaxCrestFactor" 
        };
        foreach (var m in metrics) {
            string nodePath = $"{userId}/{deviceCode}/{m}";
            var item = new MonitoredItem(_subscription.DefaultItem) {
                StartNodeId = new NodeId(nodePath, (ushort)_nsIndex),
                DisplayName = m,
                MonitoringMode = MonitoringMode.Reporting,
                SamplingInterval = 500
            };
            item.Filter = new DataChangeFilter() { Trigger = DataChangeTrigger.StatusValue };

            item.Notification += (mon, ev) => {
                if (ev.NotificationValue is MonitoredItemNotification n) {
                    if (Opc.Ua.StatusCode.IsGood(n.Value.StatusCode) && n.Value.Value != null) {
                        try {
                            float floatValue = Convert.ToSingle(n.Value.Value);
                            _hub.Clients.Group(deviceCode).SendAsync("ReceiveTelemetry", deviceCode, m, floatValue);
                        } catch { }
                    }
                }
            };
            _subscription.AddItem(item);
        }
        await _subscription.ApplyChangesAsync();
        _activeDevices[trackingKey] = true;
        Console.WriteLine($"📡 İzleme Aktif: {userId}/{deviceCode}");
    }

    private ApplicationConfiguration CreateConfig() {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string certPath = Path.Combine(baseDir, "OPC", "Certificates");
        return new ApplicationConfiguration {
            ApplicationName = "WiserSense", ApplicationType = ApplicationType.Client,
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 },
            SecurityConfiguration = new SecurityConfiguration {
                AutoAcceptUntrustedCertificates = true,
                ApplicationCertificate = new CertificateIdentifier { StoreType = "Directory", StorePath = Path.Combine(certPath, "Own"), SubjectName = "WiserSense" },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(certPath, "Issuers") },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(certPath, "Peers") },
                RejectedCertificateStore = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(certPath, "Rejected") }
            }
        };
    }
}