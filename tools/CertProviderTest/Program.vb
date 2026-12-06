Imports System.IO
Imports System.Net
Imports System.Net.Security
Imports System.Net.Sockets
Imports System.Security.Cryptography
Imports System.Security.Cryptography.X509Certificates
Imports EveryTongue.Services.Infrastructure

' Tests CustomCertificateProvider (user-supplied HTTPS certificate) with SYNTHETIC
' certificates only: a test root CA -> intermediate -> leaf for "everytongue.test".
' Each case prints PASS/FAIL; exit code 0 = all pass.
'   dotnet run --project "D:\Src\EveryTongue\tools\CertProviderTest" -- "D:\Src\_scratch\certtest"
Module Program
    Private _fails As Integer

    Function Main(args As String()) As Integer
        If args.Length < 1 Then
            Console.WriteLine("usage: CertProviderTest <empty work folder>")
            Console.WriteLine("       CertProviderTest --get <https url> <root.pem>   (HTTP/2 request, trusting only that root)")
            Return 2
        End If
        If args(0) = "--get" AndAlso args.Length >= 3 Then Return Http2Get(args(1), args(2))
        If args(0) = "--fwrule" AndAlso args.Length >= 2 Then
            ' Read-only: ports of a firewall rule as ServerController sees them (no admin needed).
            Dim controllerType = GetType(CustomCertificateProvider).Assembly.GetType("EveryTongue.Controllers.ServerController", throwOnError:=True)
            Dim m = controllerType.GetMethod("FirewallRulePorts",
                Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Static)
            Dim ports = CType(m.Invoke(Nothing, New Object() {args(1)}), HashSet(Of Integer))
            Console.WriteLine($"rule '{args(1)}': ports [{String.Join(",", ports.OrderBy(Function(p) p))}]")
            Return 0
        End If
        Dim dir = args(0)
        Directory.CreateDirectory(dir)

        Dim root = MakeCa("CN=EveryTongue Test Root", Nothing, Nothing)
        Dim inter = MakeCa("CN=EveryTongue Test Intermediate", root.Cert, root.Key)
        Dim leaf1 = MakeLeaf("everytongue.test", inter.Cert, inter.Key, 1)

        ' PEM pair: certificate file = leaf + intermediate (what win-acme/certbot write)
        Dim pemCert = Path.Combine(dir, "everytongue.test-chain.pem")
        Dim pemKey = Path.Combine(dir, "everytongue.test-key.pem")
        WritePem(pemCert, pemKey, leaf1, inter.Cert)

        ' PFX with password, containing leaf + intermediate
        Dim pfx = Path.Combine(dir, "everytongue.test.pfx")
        WritePfx(pfx, leaf1, inter.Cert, "test-pw")

        ' 0. Control FIRST: a file WITHOUT the intermediate must fail the chain check,
        ' or the "chain sent" cases below prove nothing. It must run before any
        ' handshake: Windows caches intermediates it has seen for the process.
        Dim leafOnly = Path.Combine(dir, "leaf-only.pem")
        File.WriteAllText(leafOnly, leaf1.ExportCertificatePem() & vbLf)
        Dim leafOnlyProv As New CustomCertificateProvider(leafOnly, pemKey, "")
        leafOnlyProv.TryLoad()
        Check("control: no intermediate -> handshake fails", Not Handshake(leafOnlyProv, root.Cert, "everytongue.test"))

        ' 1. PEM loads, host name read from the certificate
        Dim pemProv As New CustomCertificateProvider(pemCert, pemKey, "")
        Check("PEM pair loads", pemProv.TryLoad())
        Check("host name from certificate", pemProv.FirstHostName() = "everytongue.test", pemProv.FirstHostName())

        ' 2. TLS handshake: client trusts ONLY the root, so it must receive the intermediate
        Check("PEM handshake verifies (chain sent)", Handshake(pemProv, root.Cert, "everytongue.test"))
        Check("wrong host name is rejected", Not Handshake(pemProv, root.Cert, "other.test"))

        ' 3. PFX loads with its password, and the handshake verifies
        Dim pfxProv As New CustomCertificateProvider(pfx, "", "test-pw")
        Check("PFX loads with password", pfxProv.TryLoad())
        Check("PFX handshake verifies (chain sent)", Handshake(pfxProv, root.Cert, "everytongue.test"))
        Check("PFX with wrong password fails", Not New CustomCertificateProvider(pfx, "", "nope").TryLoad())

        ' 4. Missing key / missing file fail cleanly
        Check("PEM without key fails", Not New CustomCertificateProvider(pemCert, "", "").TryLoad())
        Check("missing file fails", Not New CustomCertificateProvider(Path.Combine(dir, "nothing.pem"), pemKey, "").TryLoad())

        ' 5. Renewal: rewrite the files with a new leaf -> reloaded after the check interval
        Dim serial1 = pemProv.CurrentContext().TargetCertificate.SerialNumber
        Dim leaf2 = MakeLeaf("everytongue.test", inter.Cert, inter.Key, 2)
        WritePem(pemCert, pemKey, leaf2, inter.Cert)
        File.SetLastWriteTimeUtc(pemCert, DateTime.UtcNow.AddMinutes(1))
        File.SetLastWriteTimeUtc(pemKey, DateTime.UtcNow.AddMinutes(1))
        ForceRecheck(pemProv)
        Dim serial2 = pemProv.CurrentContext().TargetCertificate.SerialNumber
        Check("renewed file is reloaded", serial1 <> serial2, $"{serial1} -> {serial2}")

        ' 6. A broken renewal keeps the previous certificate in service
        File.WriteAllText(pemCert, "not a certificate")
        File.SetLastWriteTimeUtc(pemCert, DateTime.UtcNow.AddMinutes(2))
        ForceRecheck(pemProv)
        Dim serial3 = pemProv.CurrentContext()?.TargetCertificate.SerialNumber
        Check("broken file keeps the previous certificate", serial3 = serial2, If(serial3, "(none)"))

        ' Files for an end-to-end check against the real server (EveryTongue.Lite +
        ' curl --cacert root.pem): a valid chain + key and the test root.
        Dim leafE2e = MakeLeaf("localhost", inter.Cert, inter.Key, 3)
        WritePem(Path.Combine(dir, "e2e-chain.pem"), Path.Combine(dir, "e2e-key.pem"), leafE2e, inter.Cert)
        File.WriteAllText(Path.Combine(dir, "root.pem"), root.Cert.ExportCertificatePem() & vbLf)

        Console.WriteLine(If(_fails = 0, "ALL CASES PASS", $"{_fails} CASE(S) FAILED"))
        Return If(_fails = 0, 0, 1)
    End Function

    ''' <summary>GET over HTTP/2 only (no fallback), validating the server chain against one root.</summary>
    Private Function Http2Get(url As String, rootPem As String) As Integer
        Dim root = X509Certificate2.CreateFromPem(File.ReadAllText(rootPem))
        Dim handler As New Net.Http.SocketsHttpHandler()
        handler.SslOptions.RemoteCertificateValidationCallback =
            Function(sender, cert, chain, errors)
                If errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) Then Return False
                Dim ch As New X509Chain()
                ch.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust
                ch.ChainPolicy.CustomTrustStore.Add(root)
                ch.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck
                For Each el In chain.ChainElements
                    ch.ChainPolicy.ExtraStore.Add(el.Certificate)
                Next
                Return ch.Build(New X509Certificate2(cert))
            End Function
        Using http As New Net.Http.HttpClient(handler)
            Dim req As New Net.Http.HttpRequestMessage(Net.Http.HttpMethod.Get, url) With {
                .Version = HttpVersion.Version20,
                .VersionPolicy = Net.Http.HttpVersionPolicy.RequestVersionExact}
            Try
                Dim resp = http.SendAsync(req).GetAwaiter().GetResult()
                Console.WriteLine($"HTTP/{resp.Version} {CInt(resp.StatusCode)}")
                Return If(resp.IsSuccessStatusCode AndAlso resp.Version = HttpVersion.Version20, 0, 1)
            Catch ex As Exception
                Console.WriteLine($"FAILED: {ex.GetBaseException().Message}")
                Return 1
            End Try
        End Using
    End Function

    Private Sub Check(name As String, ok As Boolean, Optional detail As String = "")
        Console.WriteLine($"{If(ok, "PASS", "FAIL")}  {name}{If(detail.Length > 0, "   (" & detail & ")", "")}")
        If Not ok Then _fails += 1
    End Sub

    ''' <summary>Expire the provider's 30 s re-check timer (private field) so the test needn't wait.</summary>
    Private Sub ForceRecheck(p As CustomCertificateProvider)
        Dim f = GetType(CustomCertificateProvider).GetField("_nextCheckUtc", Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Instance)
        f.SetValue(p, DateTime.MinValue)
    End Sub

    Private Function MakeCa(subject As String, issuer As X509Certificate2, issuerKey As RSA) As (Cert As X509Certificate2, Key As RSA)
        Dim key = RSA.Create(2048)
        Dim req As New CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        req.CertificateExtensions.Add(New X509BasicConstraintsExtension(True, False, 0, True))
        req.CertificateExtensions.Add(New X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign Or X509KeyUsageFlags.CrlSign, True))
        req.CertificateExtensions.Add(New X509SubjectKeyIdentifierExtension(req.PublicKey, False))
        Dim cert As X509Certificate2
        If issuer Is Nothing Then
            cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2))
        Else
            Dim serial = New Byte() {1, 2, 3, 4}
            cert = req.Create(issuer.SubjectName, X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                              DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), serial)
        End If
        Return (cert, key)
    End Function

    Private Function MakeLeaf(host As String, issuer As X509Certificate2, issuerKey As RSA, serial As Byte) As X509Certificate2
        Dim key = RSA.Create(2048)
        Dim req As New CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        req.CertificateExtensions.Add(New X509BasicConstraintsExtension(False, False, 0, False))
        req.CertificateExtensions.Add(New X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature Or X509KeyUsageFlags.KeyEncipherment, True))
        req.CertificateExtensions.Add(New X509EnhancedKeyUsageExtension(New OidCollection From {New Oid("1.3.6.1.5.5.7.3.1")}, False))
        Dim san As New SubjectAlternativeNameBuilder()
        san.AddDnsName(host)
        req.CertificateExtensions.Add(san.Build())
        Dim cert = req.Create(issuer.SubjectName, X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                              DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90), New Byte() {9, serial})
        Return cert.CopyWithPrivateKey(key)
    End Function

    Private Sub WritePem(certPath As String, keyPath As String, leaf As X509Certificate2, inter As X509Certificate2)
        File.WriteAllText(certPath, leaf.ExportCertificatePem() & vbLf & inter.ExportCertificatePem() & vbLf)
        File.WriteAllText(keyPath, leaf.GetRSAPrivateKey().ExportPkcs8PrivateKeyPem() & vbLf)
    End Sub

    Private Sub WritePfx(pfxPath As String, leaf As X509Certificate2, inter As X509Certificate2, pw As String)
        Dim col As New X509Certificate2Collection From {leaf, New X509Certificate2(inter.RawData)}
        File.WriteAllBytes(pfxPath, col.Export(X509ContentType.Pkcs12, pw))
    End Sub

    ''' <summary>Loopback TLS handshake: server uses the provider's context; the client
    ''' trusts only the test root and checks the host name.</summary>
    Private Function Handshake(p As CustomCertificateProvider, root As X509Certificate2, host As String) As Boolean
        Dim listener As New TcpListener(IPAddress.Loopback, 0)
        listener.Start()
        Dim port = CType(listener.LocalEndpoint, IPEndPoint).Port
        Try
            Dim serverTask = Task.Run(Async Function()
                                          Using sock = Await listener.AcceptTcpClientAsync()
                                              Using ssl As New SslStream(sock.GetStream())
                                                  Try
                                                      Await ssl.AuthenticateAsServerAsync(New SslServerAuthenticationOptions With {
                                                          .ServerCertificateContext = p.CurrentContext()})
                                                  Catch ex As Exception
                                                      ' The client rejecting the certificate aborts the server side too - expected in the negative cases.
                                                      Return
                                                  End Try
                                              End Using
                                          End Using
                                      End Function)
            Using client As New TcpClient()
                client.Connect(IPAddress.Loopback, port)
                Using ssl As New SslStream(client.GetStream(), False,
                    Function(sender, cert, chain, errors)
                        If errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) Then Return False
                        Dim ch As New X509Chain()
                        ch.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust
                        ch.ChainPolicy.CustomTrustStore.Add(root)
                        ch.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck
                        ' The test intermediate exists nowhere but in the server's handshake,
                        ' so if it is in the received chain it came over the wire.
                        For Each el In chain.ChainElements
                            ch.ChainPolicy.ExtraStore.Add(el.Certificate)
                        Next
                        For Each extra In chain.ChainPolicy.ExtraStore
                            ch.ChainPolicy.ExtraStore.Add(extra)
                        Next
                        Return ch.Build(New X509Certificate2(cert))
                    End Function)
                    Try
                        ssl.AuthenticateAsClient(host)
                        serverTask.Wait(5000)
                        Return ssl.IsAuthenticated
                    Catch ex As Exception
                        Return False
                    End Try
                End Using
            End Using
        Finally
            listener.Stop()
        End Try
    End Function
End Module
