using DeckSyncVault.Plugin;
using DeckSyncVault.Plugin.Integration;
using MacroDeck.Plugin.Hosting;
using MacroDeck.Plugin.Serilog;

var builder = MacroDeckPlugin.CreatePlugin(args)
	.UseMacroDeckLogging()
	.UseLocalization(Strings.LocalizationCatalog)
	.RegisterIntegration<PluginIntegration>();

builder.Services.AddDeckSyncVaultHostStorage(
	configureLanSync: opts =>
	{
		opts.AutoStartListener = true;
		opts.EnableDiscovery = true;
		opts.EnableRealtimeAutoSync = true;
		var portRaw = Environment.GetEnvironmentVariable("DECK_SYNC_VAULT_LAN_PORT");
		if (int.TryParse(portRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var customPort)
			&& customPort is >= 1 and <= 65535)
		{
			opts.ListenPort = customPort;
		}
	});

var plugin = builder.Build();
await plugin.RunAsync();
