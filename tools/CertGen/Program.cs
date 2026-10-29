using System;
using System.IO;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Configuration;

// Creates the OPC UA application certificate for the Unity client in <project root>/pki/own.
// Run once, and again when the certificate expires:  dotnet run --project tools/CertGen
// Unity (Mono) can load this certificate but cannot create it (decision 15).
static class Program
{
    // MUST match OpcUaMachineIO.CreateConfiguration, or Unity will not recognise the certificate as its own.
    const string ApplicationName = "ConveyorTwin Unity Client";
    const string SubjectName = "CN=ConveyorTwin Unity Client, O=ConveyorTwin";
    static string ApplicationUri => $"urn:{Utils.GetHostName()}:ConveyorTwin:UnityClient";

    const ushort LifetimeInMonths = 12;

    static async Task<int> Main()
    {
        string projectRoot = FindUnityProjectRoot();
        string pki = Path.Combine(projectRoot, "pki");
        Console.WriteLine($"Unity project: {projectRoot}");

        var config = new ApplicationConfiguration
        {
            ApplicationName = ApplicationName,
            ApplicationUri = ApplicationUri,
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pki, "own"),
                    SubjectName = SubjectName,
                },
                TrustedPeerCertificates = DirectoryStore(pki, "trusted"),
                TrustedIssuerCertificates = DirectoryStore(pki, "issuer"),
                RejectedCertificateStore = DirectoryStore(pki, "rejected"),
                MinimumCertificateKeySize = 2048,
            },
            ClientConfiguration = new ClientConfiguration(),
        };
        await config.Validate(ApplicationType.Client);

        // Loads the certificate if a valid one exists, otherwise creates it (RSA 2048, SHA-256).
        var application = new ApplicationInstance(config);
        bool ok = await application.CheckApplicationInstanceCertificates(true, LifetimeInMonths);
        if (!ok)
        {
            Console.Error.WriteLine("Certificate check failed.");
            return 1;
        }

        using var certificate = await config.SecurityConfiguration.ApplicationCertificate.Find(false);
        Console.WriteLine($"Certificate: {certificate.Subject}");
        Console.WriteLine($"Thumbprint:  {certificate.Thumbprint}");
        Console.WriteLine($"Valid until: {certificate.NotAfter:yyyy-MM-dd}");
        Console.WriteLine($"Folder:      {Path.Combine(pki, "own")}  (git-ignored, contains the PRIVATE key)");
        return 0;
    }

    static CertificateTrustList DirectoryStore(string pki, string folder) => new CertificateTrustList
    {
        StoreType = CertificateStoreType.Directory,
        StorePath = Path.Combine(pki, folder),
    };

    // Walks up from the current folder until it finds the Unity project (Assets + ProjectSettings).
    static string FindUnityProjectRoot()
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir != null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Assets")) &&
                Directory.Exists(Path.Combine(dir.FullName, "ProjectSettings")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Run CertGen from inside the Unity project folder.");
    }
}
