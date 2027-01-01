// Copyright (C) 2027 Martin Renner
// LGPL-3.0-or-later (see file COPYING and COPYING.LESSER)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GameReaderCommon;
using log4net;
using log4net.Appender;
using log4net.Layout;
using log4net.Repository.Hierarchy;
using SimHub.Plugins.PropertyServer.Comm;
using SimHub.Plugins.PropertyServer.Property;
using SimHub.Plugins.PropertyServer.Settings;
using SimHub.Plugins.PropertyServer.ShakeIt;
using SimHub.Plugins.PropertyServer.Ui;

namespace SimHub.Plugins.PropertyServer
{
    [PluginName("Property Server")]
    [PluginAuthor("Martin Renner")]
    [PluginDescription("Provides a network server for read access to game properties - v" + ThisAssembly.AssemblyFileVersion)]
    public class PropertyServerPlugin : IDataPlugin, IPluginV2, IWPFSettingsV2, IInputPlugin, ISimHub
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(PropertyServerPlugin));
        private GeneralSettings _settings = new GeneralSettings();
        private Server _server;
        private long _lastDataUpdate;
        private readonly SubscriptionManager _subscriptionManager = new SubscriptionManager();
        private readonly RawDataManager _rawDataManager = new RawDataManager();
        private ShakeItAccessor _shakeItAccessor;
        private int _unhandledExceptionCount;

        public PluginManager PluginManager { get; set; }

        public void Init(PluginManager pluginManager)
        {
            _settings = this.ReadCommonSettings("GeneralSettings", () => new GeneralSettings());

            // Add our own log file for our plugin.
            var appender = new RollingFileAppender
            {
                File = "logs/PropertyServer.log",
                Name = "FileAppender",
                MaxFileSize = 1 * 1024 * 1024,
                MaxSizeRollBackups = 5,
                RollingStyle = RollingFileAppender.RollingMode.Size,
                Layout = new PatternLayout(
                    "%date{yyyy-MM-dd HH:mm:ss,fff} %-5level [%-15.15thread] %-30.30logger [cid:%-6.6property{client}] - %message%newline")
            };
            appender.ActivateOptions();

            var namespaceLogger = GetNamespaceLogger();
            namespaceLogger.Additivity = false;
            namespaceLogger.AddAppender(appender);
            namespaceLogger.Level = _settings.LogLevel.ToLog4Net();

            Log.Info($"===== Starting plugin, version {ThisAssembly.AssemblyFileVersion} =====");

            _shakeItAccessor = new ShakeItAccessor();

            _server = new Server(this, _subscriptionManager, _settings.ListenAddress.ToIpAddress(), _settings.Port);
        }

        public void PluginManagerLoaded(PluginManager pluginManager)
        {
            // Move execution of server into a new task/thread (away from SimHub thread). The server is async, but we
            // do not want to put any unnecessary load onto the SimHub thread.
            _ = Task.Run(_server.Start);
        }

        public void End(PluginManager pluginManager)
        {
            Log.Info("Shutting down plugin");
            _server?.Stop();
            this.SaveCommonSettings("GeneralSettings", _settings);
        }

        public void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            PropertyServerDataUpdate(pluginManager, ref data);
        }

        // ReSharper disable once UnusedParameter.Local
        private void PropertyServerDataUpdate(PluginManager pluginManager, ref GameData data)
        {
            // We are not real time. As we do reflection, we are nice to the SimHub thread.
            const long updateMillis = 100;

            var now = DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond;
            if (now - _lastDataUpdate < updateMillis) return;

            try
            {
                DataUpdateInternal(data);
            }
            catch (Exception e)
            {
                // We are on the critical path of the SimHub thread. Writing excessive logs does not help and is I/O intensive.
                // So we stop reporting unhandled exceptions after a specific limit.
                if (_unhandledExceptionCount < 50)
                {
                    _unhandledExceptionCount++;
                    Log.Error($"Oh no, we have an unhandled exception: {e}");
                    if (_unhandledExceptionCount >= 50)
                    {
                        Log.Error($"Reached limit of more than {_unhandledExceptionCount} unhandled exceptions.");
                        Log.Error("Not reporting any more exceptions, but most probably the problem still exists.");
                    }
                }
            }

            _lastDataUpdate = now;
        }

        private async void DataUpdateInternal(GameData data)
        {
            var rawData = data?.NewData?.GetRawDataObject();
            _rawDataManager.UpdateObjects(rawData);

            var properties = await _subscriptionManager.GetProperties();
            foreach (var simHubProperty in properties.Values)
            {
                // TODO Better performance: Collect all changed Properties and dispatch them in a Task
                switch (simHubProperty.PropertySource)
                {
                    case PropertySource.GameData:
                        await simHubProperty.UpdateFromObject(data);
                        break;
                    case PropertySource.StatusDataBase:
                        await simHubProperty.UpdateFromObject(data?.NewData);
                        break;
                    case PropertySource.AccGraphics:
                        await simHubProperty.UpdateFromObject(_rawDataManager.AccGraphics);
                        break;
                    case PropertySource.AccPhysics:
                        await simHubProperty.UpdateFromObject(_rawDataManager.AccPhysics);
                        break;
                    case PropertySource.Generic:
                        await simHubProperty.UpdateFromObject(PluginManager);
                        break;
                    case PropertySource.ShakeItBass:
                    case PropertySource.ShakeItMotors:
                        await simHubProperty.UpdateFromObject(_shakeItAccessor);
                        break;
                    default:
                        throw new ArgumentException($"Unknown PropertySource {simHubProperty.PropertySource}");
                }
            }
        }

        private Logger GetNamespaceLogger()
        {
            var namespaceLogger = LogManager.GetLogger(typeof(PropertyServerPlugin).Namespace);
            return (Logger)namespaceLogger.Logger;
        }

        public Control GetWPFSettingsControl(PluginManager pluginManager)
        {
            var settingsViewModel = new SettingsViewModel(this, _settings);
            settingsViewModel.LogLevelChangedEvent += (sender, args) => GetNamespaceLogger().Level = _settings.LogLevel.ToLog4Net();

            return new SettingsControl { DataContext = settingsViewModel };
        }

        public ImageSource PictureIcon
        {
            get
            {
                var dictionary = new ResourceDictionary { Source = new Uri("pack://application:,,,/PropertyServer;component/PreCommon/Ui/IconResources.xaml") };
                return dictionary["DiPropertyServer"] as ImageSource;
            }
        }

        public string LeftMenuTitle => "Property Server";

        #region ISimHub Implementation

        public void TriggerInput(string inputName)
        {
            PluginManager.TriggerInput(inputName, typeof(PropertyServerPlugin), PressType.Default);
        }

        public void TriggerInputPressed(string inputName)
        {
            PluginManager.TriggerInputPress(inputName, typeof(PropertyServerPlugin));
        }

        public void TriggerInputReleased(string inputName)
        {
            PluginManager.TriggerInputRelease(inputName, typeof(PropertyServerPlugin));
        }

        public ICollection<Profile> ShakeItBassStructure()
        {
            return _shakeItAccessor.BassProfiles();
        }

        public EffectsContainerBase FindShakeItBassEffect(Guid id)
        {
            return _shakeItAccessor.FindBassEffect(id);
        }

        public ICollection<Profile> ShakeItMotorsStructure()
        {
            return _shakeItAccessor.MotorsProfiles();
        }

        public EffectsContainerBase FindShakeItMotorsEffect(Guid id)
        {
            return _shakeItAccessor.FindMotorsEffect(id);
        }

        public ICollection<string> GetAllPropertyNames()
        {
            return PluginManager?.GetAllPropertiesNames() ?? (ICollection<string>)Array.Empty<string>();
        }

        public void RestartSimHub()
        {
            PluginManager.RequestApplicationExit(true);
        }

        #endregion
    }
}
