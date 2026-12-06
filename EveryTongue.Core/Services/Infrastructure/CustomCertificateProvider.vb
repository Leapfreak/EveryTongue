Imports System.IO
Imports System.Net.Security
Imports System.Security.Cryptography.X509Certificates

Namespace Services.Infrastructure
    ''' <summary>
    ''' Serves a user-supplied HTTPS certificate (e.g. Let's Encrypt for a real
    ''' domain name) instead of the built-in self-signed one, so phones connect
    ''' without certificate warnings.
    ''' Accepts a .pfx (optional password) or a .pem/.crt certificate file
    ''' (leaf first, then the intermediates) with a separate .pem private key -
    ''' the files win-acme and certbot write. The full chain is sent to clients
    ''' (Android needs the intermediates). The files are re-checked at most every
    ''' 30 s on new connections and reloaded when they change, so a renewal needs
    ''' no restart; a failed reload keeps serving the previous certificate.
    ''' </summary>
    Public Class CustomCertificateProvider
        Private ReadOnly _certPath As String
        Private ReadOnly _keyPath As String
        Private ReadOnly _password As String
        Private ReadOnly _lock As New Object()
        Private _context As SslStreamCertificateContext
        Private _leaf As X509Certificate2
        Private _loadedStamp As String = ""
        Private _nextCheckUtc As DateTime = DateTime.MinValue
        Private Shared ReadOnly CheckInterval As TimeSpan = TimeSpan.FromSeconds(30)

        Public Sub New(certPath As String, keyPath As String, password As String)
            _certPath = If(certPath, "")
            _keyPath = If(keyPath, "")
            _password = If(password, "")
        End Sub

        ''' <summary>Load now. False (and logged) when the files can't be used.</summary>
        Public Function TryLoad() As Boolean
            SyncLock _lock
                Return Reload(force:=True)
            End SyncLock
        End Function

        ''' <summary>The current certificate context; reloads first if the files changed.</summary>
        Public Function CurrentContext() As SslStreamCertificateContext
            SyncLock _lock
                If DateTime.UtcNow >= _nextCheckUtc Then
                    _nextCheckUtc = DateTime.UtcNow + CheckInterval
                    Reload(force:=False)
                End If
                Return _context
            End SyncLock
        End Function

        ''' <summary>First non-wildcard DNS name in the loaded certificate, or "".</summary>
        Public Function FirstHostName() As String
            SyncLock _lock
                Return FirstDnsName(_leaf)
            End SyncLock
        End Function

        Public Shared Function FirstDnsName(cert As X509Certificate2) As String
            If cert Is Nothing Then Return ""
            For Each ext In cert.Extensions
                Dim san = TryCast(ext, X509SubjectAlternativeNameExtension)
                If san Is Nothing Then Continue For
                For Each name In san.EnumerateDnsNames()
                    If Not name.StartsWith("*", StringComparison.Ordinal) Then Return name
                Next
            Next
            Return ""
        End Function

        Private Function Stamp() As String
            Dim s = File.GetLastWriteTimeUtc(_certPath).Ticks.ToString()
            If _keyPath.Length > 0 AndAlso File.Exists(_keyPath) Then s &= "|" & File.GetLastWriteTimeUtc(_keyPath).Ticks.ToString()
            Return s
        End Function

        Private Function Reload(force As Boolean) As Boolean
            Try
                If Not File.Exists(_certPath) Then
                    Throw New FileNotFoundException($"certificate file not found: {_certPath}")
                End If
                Dim newStamp = Stamp()
                If Not force AndAlso newStamp = _loadedStamp Then Return True

                Dim loaded = LoadFiles()
                Dim leaf = loaded.Leaf
                If leaf.NotAfter < DateTime.Now Then
                    Throw New InvalidOperationException($"certificate expired on {leaf.NotAfter:yyyy-MM-dd}")
                End If
                _context = SslStreamCertificateContext.Create(leaf, loaded.Chain, offline:=True)
                _leaf = leaf
                _loadedStamp = newStamp
                AppLogger.Log(LogEvents.SERVER_CERT_LOADED,
                    $"HTTPS certificate {If(force, "loaded", "reloaded")}: {leaf.Subject}, host '{FirstDnsName(leaf)}', " &
                    $"expires {leaf.NotAfter:yyyy-MM-dd}, {loaded.Chain.Count} chain certificate(s), file {_certPath}")
                Return True
            Catch ex As Exception
                ' Keep serving the previous certificate (if any); stop retrying this
                ' exact file version until it changes again.
                Try
                    If File.Exists(_certPath) Then _loadedStamp = Stamp()
                Catch
                    ' Stamp failed too (file locked mid-write): the next check retries.
                End Try
                AppLogger.Log(LogEvents.SERVER_CERT_ERROR,
                    $"HTTPS certificate {_certPath} could not be used: {ex.Message}" &
                    If(_context Is Nothing, " - using the built-in self-signed certificate", " - still serving the previous certificate"))
                Return False
            End Try
        End Function

        Private Function LoadFiles() As (Leaf As X509Certificate2, Chain As X509Certificate2Collection)
            Dim all As New X509Certificate2Collection()
            Dim leaf As X509Certificate2

            If Path.GetExtension(_certPath).Equals(".pfx", StringComparison.OrdinalIgnoreCase) OrElse
               Path.GetExtension(_certPath).Equals(".p12", StringComparison.OrdinalIgnoreCase) Then
                all.Import(_certPath, If(_password.Length = 0, Nothing, _password), X509KeyStorageFlags.Exportable)
                leaf = all.Cast(Of X509Certificate2)().FirstOrDefault(Function(c) c.HasPrivateKey)
                If leaf Is Nothing Then Throw New InvalidOperationException("the .pfx file contains no certificate with a private key")
            Else
                If _keyPath.Length = 0 Then Throw New InvalidOperationException("a .pem/.crt certificate needs its private key file")
                If Not File.Exists(_keyPath) Then Throw New FileNotFoundException($"private key file not found: {_keyPath}")
                all.ImportFromPemFile(_certPath)
                leaf = X509Certificate2.CreateFromPemFile(_certPath, _keyPath)
            End If

            ' Windows SChannel cannot use an ephemeral (in-memory) private key - round-trip
            ' through PKCS#12 so the key is usable by SslStream.
            Dim usable As New X509Certificate2(leaf.Export(X509ContentType.Pkcs12))

            Dim chain As New X509Certificate2Collection()
            For Each c In all
                If Not c.Thumbprint.Equals(usable.Thumbprint, StringComparison.OrdinalIgnoreCase) Then chain.Add(c)
            Next
            Return (usable, chain)
        End Function
    End Class
End Namespace
