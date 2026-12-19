// Copyright (C) 2026 Martin Renner
// LGPL-3.0-or-later (see file COPYING and COPYING.LESSER)

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using log4net;

namespace SimHub.Plugins.PropertyServer.Comm
{
    /// <summary>
    /// Server listening for TCP connections and dispatching them to <c>Client</c> objects.
    /// </summary>
    public class Server
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(Server));
        private static int _clientId;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _lifecycleLock = new object();
        private TcpListener _tcpListener;
        private long _running;
        private bool _stopping;
        private readonly List<Client> _clients = new List<Client>();
        private readonly ISimHub _simHub;
        private readonly SubscriptionManager _subscriptionManager;
        private readonly IPAddress _listenAddress;
        private readonly int _port;

        private bool Running
        {
            get => Interlocked.Read(ref _running) == 1;
            set => Interlocked.Exchange(ref _running, Convert.ToInt64(value));
        }

        public Server(ISimHub simHub, SubscriptionManager subscriptionManager, IPAddress listenAddress, int port)
        {
            _simHub = simHub;
            _subscriptionManager = subscriptionManager;
            _listenAddress = listenAddress;
            _port = port;
        }

        /// <summary>
        /// Starts the server which is listening for connections. This method is blocking until "Stop()" is getting called.
        /// </summary>
        public async Task Start()
        {
            lock (_lifecycleLock)
            {
                if (_stopping) return;

                _tcpListener = new TcpListener(_listenAddress, _port);
                _tcpListener.Start();
                Running = true;
                Log.Info($"Listening on port {_port}");
            }

            while (Running)
            {
                try
                {
                    var tcpClient = await _tcpListener.AcceptTcpClientAsync();
                    lock (_lifecycleLock)
                    {
                        if (_stopping)
                        {
                            tcpClient.Close();
                            continue;
                        }

                        LogicalThreadContext.Properties["client"] = Interlocked.Increment(ref _clientId);
                        Log.Info($"New connection from client {tcpClient.Client.RemoteEndPoint}");
                        var client = new Client(_simHub, _subscriptionManager, tcpClient);
                        _clients.Add(client);
                        var clientTask = client.Start(_cts.Token);

#pragma warning disable CS4014
                        clientTask.ContinueWith(t =>
#pragma warning restore CS4014
                        {
                            Log.Info("Client has finished. Removing it.");
                            lock (_lifecycleLock) _clients.Remove(client);
                        });
                    }
                }
                catch (ObjectDisposedException ode)
                {
                    // TcpListener was stopped. "_running" should be false at this moment.
                    if (Running) Log.Warn($"Server main loop got interrupted, but _running is still true: {ode}");
                    else Log.Info("Server main loop got interrupted.");
                }
                catch (SocketException) when (!Running)
                {
                    Log.Info("Server main loop got interrupted.");
                }
            }

            Log.Info("Exiting Listener");
        }

        public async Task Stop()
        {
            List<Client> clients;
            lock (_lifecycleLock)
            {
                if (_stopping) return;

                _stopping = true;
                Running = false;
                _tcpListener?.Stop();
                _cts.Cancel();
                clients = new List<Client>(_clients);
            }

            Log.Info($"Ending server, disconnecting {clients.Count} clients");
            foreach (var client in clients)
            {
                await client.Disconnect();
            }
        }
    }
}