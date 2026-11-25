using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal sealed class ProtectedProxyRelay : IDisposable
{
    private readonly Socket listener;
    private readonly Func<Socket> connectUpstream;
    private readonly Func<string, bool> allowedAuthority;
    private readonly Action unavailable;
    private readonly Action<string> tunnelOpened;
    private readonly object sync = new object();
    private readonly HashSet<Socket> active = new HashSet<Socket>();
    private readonly Semaphore slots = new Semaphore(32, 32);
    private bool disposed;

    private ProtectedProxyRelay(Socket listener, Func<Socket> connectUpstream,
        Func<string, bool> allowedAuthority, Action unavailable, Action<string> tunnelOpened)
    {
        this.listener = listener;
        this.connectUpstream = connectUpstream;
        this.allowedAuthority = allowedAuthority;
        this.unavailable = unavailable;
        this.tunnelOpened = tunnelOpened;
        var thread = new Thread(AcceptConnections) { IsBackground = true };
        thread.Start();
    }

    private sealed class PrivateSocketAddress : EndPoint
    {
        private readonly string path;

        internal PrivateSocketAddress(string path) { this.path = Path.GetFullPath(path); }
        public override AddressFamily AddressFamily { get { return AddressFamily.Unix; } }
        public override EndPoint Create(SocketAddress address) { return this; }

        public override SocketAddress Serialize()
        {
            var bytes = Encoding.UTF8.GetBytes(path);
            if (bytes.Length >= 108) throw new IOException("The protected proxy socket path is too long.");
            var address = new SocketAddress(AddressFamily.Unix, 110);
            for (int index = 0; index < bytes.Length; index++) address[index + 2] = bytes[index];
            return address;
        }
    }

    internal int Port { get { return ((IPEndPoint)listener.LocalEndPoint).Port; } }

    internal static ProtectedProxyRelay StartHost(string path, Func<Socket> connectUpstream,
        Func<string, bool> allowedAuthority, Action unavailable, Action<string> tunnelOpened)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        return Start(listener, new PrivateSocketAddress(path), connectUpstream, allowedAuthority, unavailable, tunnelOpened);
    }

    internal static ProtectedProxyRelay StartRestricted(string path, Func<string, bool> allowedAuthority, Action unavailable)
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        return Start(listener, new IPEndPoint(IPAddress.Loopback, 0), () => {
            var upstream = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { upstream.Connect(new PrivateSocketAddress(path)); return upstream; }
            catch { upstream.Dispose(); throw; }
        }, allowedAuthority, unavailable, authority => { });
    }

    private static ProtectedProxyRelay Start(Socket listener, EndPoint address, Func<Socket> connectUpstream,
        Func<string, bool> allowedAuthority, Action unavailable, Action<string> tunnelOpened)
    {
        try
        {
            listener.Bind(address);
            listener.Listen(32);
            return new ProtectedProxyRelay(listener, connectUpstream, allowedAuthority, unavailable, tunnelOpened);
        }
        catch { listener.Dispose(); throw; }
    }

    private void AcceptConnections()
    {
        try
        {
            while (true)
            {
                var client = listener.Accept();
                lock (sync)
                {
                    if (disposed || !slots.WaitOne(0)) { client.Dispose(); continue; }
                    active.Add(client);
                }
                var worker = new Thread(() => RunRequest(client)) { IsBackground = true };
                try { worker.Start(); }
            catch (SystemException) { Release(client); slots.Release(); }
            }
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private void RunRequest(Socket client)
    {
        Socket upstream = null;
        try
        {
            using (var wire = new NetworkStream(client))
            {
                wire.ReadTimeout = 12000;
                var request = ReadHeader(wire);
                var line = request.Split('\r')[0].Split(' ');
                if (line.Length != 3 || line[0] != "CONNECT" ||
                    (line[2] != "HTTP/1.0" && line[2] != "HTTP/1.1") || !allowedAuthority(line[1]))
                {
                    Write(wire, "HTTP/1.1 403 Protected Proxy Denied\r\nContent-Length: 0\r\n\r\n");
                    return;
                }

                try
                {
                    upstream = connectUpstream();
                    lock (sync)
                    {
                        if (disposed) { upstream.Dispose(); return; }
                        active.Add(upstream);
                    }
                    using (var destination = new NetworkStream(upstream))
                    {
                        destination.ReadTimeout = 12000;
                        Write(destination, "CONNECT " + line[1] + " HTTP/1.1\r\nHost: " + line[1] + "\r\n\r\n");
                        var response = ReadHeader(destination);
                        if (!response.StartsWith("HTTP/1.", StringComparison.Ordinal) ||
                            !response.Split('\r')[0].Contains(" 200 "))
                            throw new IOException("Protected upstream did not open a tunnel.");
                        Write(wire, "HTTP/1.1 200 Connection Established\r\n\r\n");
                        tunnelOpened(line[1]);
                        wire.ReadTimeout = 120000;
                        destination.ReadTimeout = 120000;
                        var reply = new Thread(() => Copy(destination, wire, client)) { IsBackground = true };
                        reply.Start();
                        Copy(wire, destination, upstream);
                        reply.Join(1500);
                    }
                }
                catch (Exception error)
                {
                    if (!(error is IOException) && !(error is SocketException) && !(error is ObjectDisposedException))
                        throw;
                    try { Write(wire, "HTTP/1.1 502 Protected Proxy Unavailable\r\nContent-Length: 0\r\n\r\n"); }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    unavailable();
                }
            }
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (upstream != null) Release(upstream);
            Release(client);
            slots.Release();
        }
    }

    private static string ReadHeader(Stream stream)
    {
        using (var data = new MemoryStream())
        {
            int tail = 0;
            while (data.Length < 8192)
            {
                int next = stream.ReadByte();
                if (next < 0) break;
                data.WriteByte((byte)next);
                tail = unchecked((tail << 8) | next);
                if (tail == 0x0d0a0d0a) return Encoding.ASCII.GetString(data.ToArray());
            }
            return "";
        }
    }

    private static void Write(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void Copy(Stream input, Stream output, Socket recipient)
    {
        try { input.CopyTo(output); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            try { recipient.Shutdown(SocketShutdown.Send); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }
    }

    private void Release(Socket socket)
    {
        lock (sync) active.Remove(socket);
        socket.Dispose();
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            listener.Dispose();
            foreach (var socket in active) socket.Dispose();
            active.Clear();
        }
    }
}
