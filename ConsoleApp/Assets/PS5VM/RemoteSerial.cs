using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace Ps5Vm
{
    public sealed class RemoteSerial : IDisposable
    {
        private const int MaximumClients = 4;
        private const int MaximumLine = 1024;
        private const int MaximumQueued = 4096;

        private readonly object gate = new object();
        private readonly TcpListener listener;
        private readonly X509Certificate2 certificate;
        private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        private readonly Queue<byte> pending = new Queue<byte>();
        private readonly byte[] pairing;
        private readonly Thread worker;
        private byte[] frame = Encoding.UTF8.GetBytes("Waiting for a guest\n");
        private bool stopped, inputAllowed;

        public int Port { get; }
        public string PairingCode => Encoding.ASCII.GetString(pairing);

        public bool InputAllowed
        {
            get { lock (gate) return inputAllowed; }
            set
            {
                lock (gate)
                {
                    inputAllowed = value;
                    if (!value) pending.Clear();
                }
            }
        }

        public RemoteSerial(IPAddress address, int port, string certificatePath, string password)
        {
            var token = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(token);
            pairing = Encoding.ASCII.GetBytes(BitConverter.ToString(token).Replace("-", ""));
#if NET9_0_OR_GREATER
            certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, password);
#else
            certificate = new X509Certificate2(certificatePath, password);
#endif
            listener = new TcpListener(address, port);

            try
            {
                if (!certificate.HasPrivateKey)
                    throw new AuthenticationException("Remote console certificate needs its private key.");
                listener.Start(MaximumClients);
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                worker = new Thread(Listen) { IsBackground = true, Name = "PS5 VM remote console" };
                worker.Start();
            }
            catch
            {
                listener.Stop();
                certificate.Dispose();
                throw;
            }
        }

        public void Publish(string output)
        {
            byte[] next = Encoding.UTF8.GetBytes(output);
            lock (gate) frame = next;
        }

        public void ClearInput()
        {
            lock (gate) pending.Clear();
        }

        public bool TryDequeue(out byte value)
        {
            lock (gate)
            {
                value = 0;
                if (pending.Count == 0 || stopped)
                    return false;
                value = pending.Dequeue();
                return true;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                inputAllowed = false;
                pending.Clear();
                listener.Stop();
                foreach (var client in clients)
                    client.Close();
                if (clients.Count == 0)
                    certificate.Dispose();
            }

            worker.Join(100);
        }

        private void Listen()
        {
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }

                lock (gate)
                {
                    if (stopped || clients.Count >= MaximumClients)
                    {
                        client.Close();
                        if (stopped) return;
                        continue;
                    }

                    clients.Add(client);
                    var thread = new Thread(() => Serve(client)) { IsBackground = true };
                    try { thread.Start(); }
                    catch (ThreadStateException)
                    {
                        clients.Remove(client);
                        client.Close();
                    }
                }
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 6000;
                    client.SendTimeout = 6000;
                    using (var tls = new SslStream(client.GetStream(), false))
                    {
                        tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                        string submitted = ReadLine(tls);
                        if (!MatchesPairing(submitted))
                        {
                            Write(tls, "DENIED\n");
                            return;
                        }

                        Write(tls, "OK\n");
                        ServeRequests(tls);
                    }
                }
            }
            catch (Exception error) when (error is IOException || error is SocketException ||
                error is ObjectDisposedException || error is AuthenticationException ||
                error is InvalidOperationException || error is NotSupportedException)
            {
                // Disconnected, timed out, or failed authentication.
            }
            finally
            {
                lock (gate)
                {
                    clients.Remove(client);
                    if (stopped && clients.Count == 0)
                        certificate.Dispose();
                }
            }
        }

        private bool MatchesPairing(string candidate)
        {
            if (candidate == null || candidate.Length != pairing.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < pairing.Length; i++)
                difference |= pairing[i] ^ candidate[i];
            return difference == 0;
        }

        private void ServeRequests(SslStream tls)
        {
            for (string request = ReadLine(tls); request != null; request = ReadLine(tls))
            {
                if (request == "VIEW")
                {
                    byte[] output;
                    bool canType;
                    lock (gate)
                    {
                        output = frame;
                        canType = inputAllowed;
                    }
                    string length = output.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Write(tls, (canType ? "CONTROL " : "VIEW ") + length + "\n");
                    tls.Write(output, 0, output.Length);
                }
                else if (request.StartsWith("INPUT ", StringComparison.Ordinal))
                    Write(tls, Enqueue(request.Substring(6)) ? "OK\n" : "DENIED\n");
                else
                {
                    Write(tls, "DENIED\n");
                    return;
                }
            }
        }

        private bool Enqueue(string encoded)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(encoded); }
            catch (FormatException) { return false; }
            if (bytes.Length == 0 || bytes.Length > 512)
                return false;
            foreach (byte value in bytes)
                if ((value < 32 || value > 126) && value != 3 && value != 8 &&
                    value != 9 && value != 13 && value != 127)
                    return false;

            lock (gate)
            {
                if (stopped || !inputAllowed || bytes.Length > MaximumQueued - pending.Count)
                    return false;
                foreach (byte value in bytes) pending.Enqueue(value);
                return true;
            }
        }

        private static string ReadLine(Stream source)
        {
            byte[] bytes = new byte[MaximumLine];
            for (int i = 0; i < bytes.Length; i++)
            {
                int next = source.ReadByte();
                if (next == -1) return null;
                if (next == '\n') return Encoding.ASCII.GetString(bytes, 0, i);
                if (next < 32 || next > 126) throw new IOException("Invalid remote request.");
                bytes[i] = (byte)next;
            }
            throw new IOException("Remote request exceeds the maximum length.");
        }

        private static void Write(SslStream tls, string value)
        {
            byte[] encoded = Encoding.ASCII.GetBytes(value);
            tls.Write(encoded, 0, encoded.Length);
        }
    }
}
