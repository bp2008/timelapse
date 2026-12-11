using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using Timelapse.Security;

namespace Timelapse.Ftp
{
	/// <summary>
	/// <para>Listens on every port of the passive range and hands incoming data connections to the session that asked for them.</para>
	/// <para>A data connection carries no identification, so it is matched by (port, client address): each PASV/EPSV reserves a
	/// port that has no other reservation for the same client address.  Different clients can share a port; one client can have
	/// at most one transfer per port, which limits its simultaneous transfers to the size of the range.  A connection that matches
	/// no reservation (another address, or nothing pending) is closed immediately, which prevents data connection theft.</para>
	/// </summary>
	public sealed class PassivePortPool
	{
		/// <summary>A reserved port waiting for (or holding) one data connection.</summary>
		public sealed class Reservation
		{
			public int Port { get; internal set; }
			internal string ClientKey;
			internal long SessionId;
			internal DateTime CreatedUtc;
			internal readonly TaskCompletionSource<Socket> Connected = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
			/// <summary>True once the session has taken the data connection (and is responsible for closing it).</summary>
			internal volatile bool Claimed;

			/// <summary>Waits for the client's data connection.  Returns null on timeout.</summary>
			public async Task<Socket> WaitAsync(TimeSpan timeout, CancellationToken ct)
			{
				Task delay = Task.Delay(timeout, ct);
				Task done = await Task.WhenAny(Connected.Task, delay).ConfigureAwait(false);
				if (done == Connected.Task)
				{
					Socket s = Connected.Task.Result;
					if (s != null)
						Claimed = true;
					return s;
				}
				ct.ThrowIfCancellationRequested();
				return null;
			}
		}

		/// <summary>Unclaimed reservations expire after this long, so an idle client cannot hold ports.</summary>
		private static readonly TimeSpan UnclaimedLifetime = TimeSpan.FromSeconds(60);

		private readonly int first, last;
		private readonly List<Socket> listeners = new List<Socket>();
		private readonly Dictionary<(int port, string client), Reservation> reservations = new Dictionary<(int, string), Reservation>();
		private readonly object sync = new object();
		private readonly CancellationTokenSource cts = new CancellationTokenSource();
		private readonly Action<IPAddress, string> log;
		private int nextIndex;

		/// <summary>Ports that failed to open, with the reason.</summary>
		public readonly List<string> Errors = new List<string>();

		/// <param name="first">First port.</param>
		/// <param name="last">Last port (inclusive).</param>
		/// <param name="bindAddresses">Addresses to listen on; empty = all.</param>
		/// <param name="log">Logs notable events (client address, message).</param>
		public PassivePortPool(int first, int last, IReadOnlyList<IPAddress> bindAddresses, Action<IPAddress, string> log)
		{
			this.first = first;
			this.last = last;
			this.log = log;
			for (int port = first; port <= last; port++)
			{
				List<Socket> opened = FtpServer.OpenListeners(bindAddresses, port, 32, out string error);
				foreach (Socket s in opened)
				{
					listeners.Add(s);
					_ = AcceptLoop(s, port);
				}
				if (error != null)
					Errors.Add(error);
			}
		}

		/// <summary>Number of ports in the range.</summary>
		public int Size => last - first + 1;

		/// <summary>
		/// Reserves a port for a data connection from <paramref name="client"/>.  Returns null if every port already has a
		/// reservation for that address (the client has as many transfers going as the range allows).
		/// </summary>
		public Reservation Reserve(IPAddress client, long sessionId)
		{
			string key = IpRange.Normalize(client).ToString();
			DateTime now = DateTime.UtcNow;
			lock (sync)
			{
				// Drop this client's reservations that were never used.
				foreach (var kv in reservations.Where(kv => kv.Key.client == key && !kv.Value.Connected.Task.IsCompleted && now - kv.Value.CreatedUtc > UnclaimedLifetime).ToList())
				{
					reservations.Remove(kv.Key);
					kv.Value.Connected.TrySetResult(null);
				}
				int size = Size;
				for (int i = 0; i < size; i++)
				{
					int port = first + (nextIndex + i) % size;
					if (reservations.ContainsKey((port, key)))
						continue;
					nextIndex = (nextIndex + i + 1) % size;
					Reservation r = new Reservation() { Port = port, ClientKey = key, SessionId = sessionId, CreatedUtc = now };
					reservations[(port, key)] = r;
					return r;
				}
			}
			return null;
		}

		/// <summary>Ends a reservation.  Closes its data connection if the session never took it.</summary>
		public void Release(Reservation r)
		{
			if (r == null)
				return;
			lock (sync)
			{
				if (reservations.TryGetValue((r.Port, r.ClientKey), out Reservation cur) && cur == r)
					reservations.Remove((r.Port, r.ClientKey));
			}
			if (!r.Connected.TrySetResult(null) && r.Connected.Task.Result is Socket s && !r.Claimed)
				FtpServer.CloseQuietly(s);
		}

		/// <summary>Number of reservations (for status).</summary>
		public int ActiveCount
		{
			get { lock (sync) return reservations.Count; }
		}

		private async Task AcceptLoop(Socket listener, int port)
		{
			while (!cts.IsCancellationRequested)
			{
				Socket s;
				try
				{
					s = await listener.AcceptAsync(cts.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					return;
				}
				catch (ObjectDisposedException)
				{
					return;
				}
				catch (SocketException ex)
				{
					if (cts.IsCancellationRequested)
						return;
					Logger.Debug(ex, "FTP passive accept on port " + port);
					await Task.Delay(100).ConfigureAwait(false);
					continue;
				}
				IPAddress remote = IpRange.Normalize(((IPEndPoint)s.RemoteEndPoint).Address);
				Reservation r;
				lock (sync)
				{
					reservations.TryGetValue((port, remote.ToString()), out r);
				}
				if (r == null || !r.Connected.TrySetResult(s))
				{
					// Not expected from this address on this port (or a second connection for the same reservation).
					log(remote, "Refused a data connection on passive port " + port + ": no transfer is pending for this address.");
					CloseQuietly(s);
				}
			}
		}

		private static void CloseQuietly(Socket s) => FtpServer.CloseQuietly(s);

		/// <summary>Stops listening and drops every reservation.</summary>
		public void Stop()
		{
			cts.Cancel();
			foreach (Socket l in listeners)
				CloseQuietly(l);
			List<Reservation> all;
			lock (sync)
			{
				all = reservations.Values.ToList();
				reservations.Clear();
			}
			foreach (Reservation r in all)
				Release(r);
		}
	}
}
