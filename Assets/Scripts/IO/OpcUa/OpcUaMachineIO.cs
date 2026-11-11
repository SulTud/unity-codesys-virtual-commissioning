using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using UnityEngine;

// Real source: OPC UA client to the CODESYS soft-PLC.
// Contains NO machine logic. It only mirrors PLC outputs and forwards button presses.
public class OpcUaMachineIO : MonoBehaviour, IMachineIO
{
    // An IPv4 literal, not "localhost": Mono's socket connect fails on names that also resolve to IPv6.
    [SerializeField] string endpointUrl = "opc.tcp://127.0.0.1:4840";
    [SerializeField] string nodeIdPrefix = "ns=4;s=|var|CODESYS Control Win V3 x64.Application.PLC_PRG.";
    [SerializeField] int publishingIntervalMs = 100;

    // Written by OPC UA background threads, read by Unity's main thread.
    // volatile: every read sees the latest written value, never a stale cached copy.
    volatile bool motorOn, greenLamp, yellowLamp, redLamp;
    volatile int state = -1; // -1 = unknown (not connected)
    volatile bool pusherExtend;
    volatile int countPassed = -1, countPushed = -1; // -1 = unknown
    volatile int faultCode = -1;                     // -1 = unknown
    volatile bool connectionLost;
    volatile bool connected; // set once the session and subscription are ready

    public bool IsConnected => connected && !connectionLost;
    public bool MotorOn => motorOn;
    public bool GreenLamp => greenLamp;
    public bool YellowLamp => yellowLamp;
    public bool RedLamp => redLamp;
    public int State => state;
    public bool PusherExtend => pusherExtend;
    public int CountPassed => countPassed;
    public int CountPushed => countPushed;
    public int FaultCode => faultCode;

    static readonly string[] ReadSignals =
    {
        "motorOn", "redLamp", "yellowLamp", "greenLamp", "state",
        "pusherExtend", "countPassed", "countPushed", "faultCode",
    };

    readonly CancellationTokenSource cts = new CancellationTokenSource();
    ISession session;
    string pkiPath;

    // ---------- 1. Connect ----------

    async void Start()
    {
        try
        {
            await ConnectAsync(cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.LogError($"[OPC UA] Connection failed: {ex.Message}");
            Debug.LogException(ex); // full stack trace: shows where it failed
            SetSafeState();
        }
    }

    async Task ConnectAsync(CancellationToken ct)
    {
        // Project root = the folder above Assets. Secrets live there, outside the build.
        string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        pkiPath = Path.Combine(projectRoot, "pki");
        Credentials credentials = LoadCredentials(Path.Combine(projectRoot, "opcua-credentials.json"));

        ApplicationConfiguration config = CreateConfiguration();
        await config.Validate(ApplicationType.Client);
        config.CertificateValidator.CertificateValidation += OnCertificateValidation;

        // Unity only LOADS our certificate; tools/CertGen creates it (decision 15).
        string ownCerts = Path.Combine(pkiPath, "own", "certs");
        if (!Directory.Exists(ownCerts) || Directory.GetFiles(ownCerts, "*.der").Length == 0)
            throw new FileNotFoundException("No client certificate in pki/own. Run: dotnet run --project tools/CertGen");
        var application = new ApplicationInstance(config);
        await application.CheckApplicationInstanceCertificates(true, 12, ct);

        EndpointDescription endpoint = await SelectSecureEndpointAsync(config, ct);
        var configuredEndpoint = new ConfiguredEndpoint(null, endpoint, EndpointConfiguration.Create(config));
        var identity = new UserIdentity(credentials.username, credentials.password);

        session = await DefaultSessionFactory.Instance.CreateAsync(
            config, configuredEndpoint, false, "ConveyorTwin Unity", 60000, identity, null, ct);
        session.KeepAlive += OnKeepAlive;

        await SubscribeAsync(ct);
        connected = true;
        Debug.Log($"[OPC UA] Connected to {endpointUrl} (Basic256Sha256, SignAndEncrypt).");
    }

    // ApplicationName, ApplicationUri and SubjectName MUST match tools/CertGen/Program.cs,
    // which creates this certificate (Unity's Mono cannot, decision 15).
    ApplicationConfiguration CreateConfiguration()
    {
        return new ApplicationConfiguration
        {
            ApplicationName = "ConveyorTwin Unity Client",
            ApplicationUri = $"urn:{Utils.GetHostName()}:ConveyorTwin:UnityClient",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiPath, "own"),
                    SubjectName = "CN=ConveyorTwin Unity Client, O=ConveyorTwin",
                },
                TrustedPeerCertificates = DirectoryStore("trusted"),
                TrustedIssuerCertificates = DirectoryStore("issuer"),
                RejectedCertificateStore = DirectoryStore("rejected"),
                AutoAcceptUntrustedCertificates = false, // decision 11: trust the server by hand
                RejectSHA1SignedCertificates = true,
                MinimumCertificateKeySize = 2048,
            },
            TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 },
        };
    }

    CertificateTrustList DirectoryStore(string folder) => new CertificateTrustList
    {
        StoreType = CertificateStoreType.Directory,
        StorePath = Path.Combine(pkiPath, folder),
    };

    // Picks exactly the endpoint we want instead of letting the library choose "the best" one.
    // Basic256Sha256, not Aes256_Sha256_RsaPss: Mono has no RSA-PSS / OAEP-SHA256 (decision 14).
    async Task<EndpointDescription> SelectSecureEndpointAsync(ApplicationConfiguration config, CancellationToken ct)
    {
        // This library version only has a blocking GetEndpoints, so run it on a worker thread.
        EndpointDescriptionCollection endpoints = await Task.Run(() =>
        {
            using DiscoveryClient discovery = DiscoveryClient.Create(config, new Uri(endpointUrl));
            return discovery.GetEndpoints(null);
        }, ct);

        EndpointDescription match = endpoints.FirstOrDefault(e =>
            e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
            e.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
            e.UserIdentityTokens.Any(t => t.TokenType == UserTokenType.UserName));
        if (match == null)
            throw new InvalidOperationException("Server has no Basic256Sha256 + SignAndEncrypt endpoint with Username login.");

        // The server announces its endpoint with its host name, which Mono cannot connect to (see endpointUrl).
        // Keep the server's security settings, but connect to the address we know works.
        match.EndpointUrl = endpointUrl;
        return match;
    }

    void OnCertificateValidation(CertificateValidator sender, CertificateValidationEventArgs e)
    {
        // We never set e.Accept. The rejected certificate is saved to pki/rejected/certs.
        Debug.LogError($"[OPC UA] Certificate not trusted ({e.Error.StatusCode}): {e.Certificate.Subject}\n" +
            $"If this is the CODESYS server, move its file from\n{Path.Combine(pkiPath, "rejected", "certs")}\n" +
            $"to\n{Path.Combine(pkiPath, "trusted", "certs")}\nand press Play again.");
    }

    // Public so the compiler knows JsonUtility may fill the fields (avoids warning CS0649).
    [Serializable]
    public class Credentials
    {
        public string username;
        public string password;
    }

    static Credentials LoadCredentials(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Missing {path}. Copy opcua-credentials.example.json and fill it in.");

        Credentials c = JsonUtility.FromJson<Credentials>(File.ReadAllText(path));
        if (string.IsNullOrEmpty(c?.username) || string.IsNullOrEmpty(c.password))
            throw new InvalidDataException("opcua-credentials.json needs both username and password.");
        return c;
    }

    // ---------- 2. Listen (Subscription) ----------

    async Task SubscribeAsync(CancellationToken ct)
    {
        var subscription = new Subscription(session.DefaultSubscription)
        {
            DisplayName = "ConveyorTwin outputs",
            PublishingInterval = publishingIntervalMs,
        };

        foreach (string signal in ReadSignals)
        {
            var item = new MonitoredItem(subscription.DefaultItem)
            {
                DisplayName = signal,
                StartNodeId = NodeId.Parse(nodeIdPrefix + signal),
                AttributeId = Attributes.Value,
                SamplingInterval = publishingIntervalMs,
            };
            item.Notification += OnValueChanged;
            subscription.AddItem(item);
        }

        session.AddSubscription(subscription);
        await subscription.CreateAsync(ct);

        // A wrong NodeId does not throw; it shows up here as a bad status per item.
        foreach (MonitoredItem item in subscription.MonitoredItems)
        {
            if (ServiceResult.IsBad(item.Status.Error))
                Debug.LogError($"[OPC UA] Cannot monitor {item.DisplayName}: {item.Status.Error.StatusCode}");
        }
    }

    // Runs on an OPC UA background thread: only store values, never touch Unity objects here.
    void OnValueChanged(MonitoredItem item, MonitoredItemNotificationEventArgs e)
    {
        if (connectionLost || !(e.NotificationValue is MonitoredItemNotification notification)) return;

        DataValue value = notification.Value;
        bool good = StatusCode.IsGood(value.StatusCode); // bad quality is shown as "off"

        switch (item.DisplayName)
        {
            case "motorOn": motorOn = good && value.Value is bool m && m; break;
            case "redLamp": redLamp = good && value.Value is bool r && r; break;
            case "yellowLamp": yellowLamp = good && value.Value is bool y && y; break;
            case "greenLamp": greenLamp = good && value.Value is bool g && g; break;
            // E_ConveyorState arrives as its INT base type (Int16); IConvertible also covers Int32.
            case "state": state = good && value.Value is IConvertible s ? s.ToInt32(null) : -1; break;
            case "pusherExtend": pusherExtend = good && value.Value is bool p && p; break;
            // UDINT arrives as UInt32; clamp instead of throwing on a background thread.
            case "countPassed": countPassed = good && value.Value is IConvertible cp ? ToCount(cp) : -1; break;
            case "countPushed": countPushed = good && value.Value is IConvertible cq ? ToCount(cq) : -1; break;
            // E_FaultCode: same INT base as state (Int16).
            case "faultCode": faultCode = good && value.Value is IConvertible f ? f.ToInt32(null) : -1; break;
        }
    }

    static int ToCount(IConvertible value) => (int)Math.Min(value.ToInt64(null), int.MaxValue);

    // ---------- 3. Write (buttons) ----------

    public void SetStartButton(bool pressed) => _ = WriteAsync("startButton", pressed);
    public void SetStopButton(bool pressed) => _ = WriteAsync("stopButton", pressed);
    public void SetEStop(bool pressed) => _ = WriteAsync("eStop", pressed);
    public void SetResetButton(bool pressed) => _ = WriteAsync("resetButton", pressed);

    public void SetPhotoEye(bool blocked) => _ = WriteAsync("photoEye", blocked);
    // colourCode is a PLC INT = OPC UA Int16: an Int32 value would be rejected (BadTypeMismatch).
    public void SetColourCode(int code) => _ = WriteAsync("colourCode", new Variant((short)code));
    public void SetPusherExtended(bool reached) => _ = WriteAsync("pusherExtended", reached);
    public void SetPusherRetracted(bool reached) => _ = WriteAsync("pusherRetracted", reached);

    Task WriteAsync(string signal, bool value) => WriteAsync(signal, new Variant(value));

    // Fire-and-forget: the caller (Update) never waits for the network. All errors are logged here.
    async Task WriteAsync(string signal, Variant value)
    {
        ISession s = session;
        if (s == null || connectionLost)
        {
            Debug.LogWarning($"[OPC UA] Not connected, {signal} = {value} was not sent.");
            return;
        }

        try
        {
            var nodesToWrite = new WriteValueCollection
            {
                new WriteValue
                {
                    NodeId = NodeId.Parse(nodeIdPrefix + signal),
                    AttributeId = Attributes.Value,
                    Value = new DataValue(value),
                },
            };
            WriteResponse response = await s.WriteAsync(null, nodesToWrite, cts.Token);

            StatusCode result = response.Results[0];
            if (StatusCode.IsBad(result))
                Debug.LogError($"[OPC UA] Write {signal} = {value} rejected by server: {result}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.LogError($"[OPC UA] Write {signal} = {value} failed: {ex.Message}");
        }
    }

    // ---------- 4. Connection loss -> safe state ----------

    // Runs on a background thread every few seconds while the session is open.
    void OnKeepAlive(ISession sender, KeepAliveEventArgs e)
    {
        if (ServiceResult.IsGood(e.Status) || connectionLost) return;

        connectionLost = true;
        SetSafeState();
        Debug.LogError($"[OPC UA] Connection lost ({e.Status}). Showing safe state. No auto-reconnect: press Play again.");
    }

    // Decision 12: no data means "show everything off", not "keep the last values".
    void SetSafeState()
    {
        motorOn = false;
        greenLamp = false;
        yellowLamp = false;
        redLamp = false;
        state = -1;
        pusherExtend = false; // valve off: the cylinder spring retracts
        countPassed = -1;
        countPushed = -1;
        faultCode = -1;
    }

    void OnDestroy()
    {
        cts.Cancel();

        ISession s = session;
        session = null;
        if (s == null) return;

        s.KeepAlive -= OnKeepAlive;
        // Close on a worker thread and wait at most 2 s, so leaving Play mode cannot hang Unity.
        Task.Run(() => s.CloseAsync(CancellationToken.None)).Wait(2000);
        s.Dispose();
    }
}
