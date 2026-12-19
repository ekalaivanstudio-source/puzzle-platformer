using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

/// <summary>
/// One end of an online co-op connection: a TCP socket carrying one text message per line.
///
/// Reading happens on a background thread; received lines wait in <see cref="TryReceive"/>
/// for the main thread, so nothing outside this class ever touches a socket from another
/// thread. Sends are small (a queue of at most a dozen commands) and are written straight
/// through under a lock.
///
/// A host is made with <see cref="Listen"/> + <see cref="AcceptAsync"/>, a guest with
/// <see cref="Connect"/>. Plain C#, no Unity API, so editor tools and tests can open a second
/// end in the same process.
/// </summary>
public sealed class CoopNetLink : IDisposable
{
    private TcpListener m_Listener;
    private TcpClient m_Client;
    private NetworkStream m_Stream;
    private Thread m_Reader;
    private readonly object m_WriteLock = new object();
    private readonly ConcurrentQueue<string> m_Inbox = new ConcurrentQueue<string>();
    private volatile bool m_Closed;
    private volatile string m_Error;

    /// <summary>The port a listening host is bound to.</summary>
    public int ListenPort { get; private set; }

    /// <summary>True while a peer is connected.</summary>
    public bool IsConnected => m_Client != null && !m_Closed && m_Stream != null;

    /// <summary>Set when the connection failed or dropped; null otherwise.</summary>
    public string Error => m_Error;

    /// <summary>True once the link has been closed by either side.</summary>
    public bool IsClosed => m_Closed;

    // ─── Host ────────────────────────────────────────────────────────────────────

    /// <summary>Starts listening on every interface. Port 0 picks a free one.</summary>
    public void Listen(int port)
    {
        m_Listener = new TcpListener(IPAddress.Any, port);
        m_Listener.Start(1);
        ListenPort = ((IPEndPoint)m_Listener.LocalEndpoint).Port;
    }

    /// <summary>Waits (on a background thread) for one guest to connect.</summary>
    public void AcceptAsync()
    {
        var t = new Thread(() =>
        {
            try
            {
                TcpClient client = m_Listener.AcceptTcpClient();
                Attach(client);
            }
            catch (Exception e)
            {
                if (!m_Closed) m_Error = e.Message;
            }
        }) { IsBackground = true, Name = "Co-op accept" };
        t.Start();
    }

    // ─── Guest ───────────────────────────────────────────────────────────────────

    /// <summary>Connects to a host, giving up after <paramref name="timeoutMs"/>. Blocks; call from a thread.</summary>
    public void Connect(IPAddress address, int port, int timeoutMs = 5000)
    {
        var client = new TcpClient();
        IAsyncResult ar = client.BeginConnect(address, port, null, null);
        if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
        {
            client.Close();
            throw new TimeoutException($"No answer from {address}:{port}.");
        }
        client.EndConnect(ar);
        Attach(client);
    }

    /// <summary>Connects on a background thread; watch <see cref="IsConnected"/> / <see cref="Error"/>.</summary>
    public void ConnectAsync(IPAddress address, int port, int timeoutMs = 5000)
    {
        var t = new Thread(() =>
        {
            try { Connect(address, port, timeoutMs); }
            catch (Exception e) { m_Error = e.Message; }
        }) { IsBackground = true, Name = "Co-op connect" };
        t.Start();
    }

    // ─── Shared ──────────────────────────────────────────────────────────────────

    private void Attach(TcpClient client)
    {
        client.NoDelay = true;
        m_Client = client;
        m_Stream = client.GetStream();
        m_Reader = new Thread(ReadLoop) { IsBackground = true, Name = "Co-op read" };
        m_Reader.Start();
    }

    private void ReadLoop()
    {
        try
        {
            using var reader = new StreamReader(m_Stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            while (!m_Closed)
            {
                string line = reader.ReadLine();
                if (line == null) break;   // the other side closed
                if (line.Length > 0) m_Inbox.Enqueue(line);
            }
            if (!m_Closed) m_Error = "Partner disconnected.";
        }
        catch (Exception e)
        {
            if (!m_Closed) m_Error = e is IOException ? "Partner disconnected." : e.Message;
        }
        m_Closed = true;
    }

    /// <summary>Sends one message. Returns false when the connection is gone.</summary>
    public bool Send(string message)
    {
        if (!IsConnected) return false;
        byte[] bytes = Encoding.UTF8.GetBytes(message.Replace('\n', ' ') + "\n");
        try
        {
            lock (m_WriteLock) m_Stream.Write(bytes, 0, bytes.Length);
            return true;
        }
        catch (Exception e)
        {
            m_Error = e.Message;
            m_Closed = true;
            return false;
        }
    }

    /// <summary>Takes the next received message, if any. Main thread.</summary>
    public bool TryReceive(out string message) => m_Inbox.TryDequeue(out message);

    public void Dispose()
    {
        m_Closed = true;
        try { m_Stream?.Close(); } catch (Exception) { }
        try { m_Client?.Close(); } catch (Exception) { }
        try { m_Listener?.Stop(); } catch (Exception) { }
        m_Stream = null;
        m_Client = null;
        m_Listener = null;
    }
}
