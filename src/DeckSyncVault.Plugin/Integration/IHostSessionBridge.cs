using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Notifications;

namespace DeckSyncVault.Plugin.Integration;

internal interface IHostSessionBridge
{
	IIntegrationContext? CurrentContext { get; }

	void ReportAuditLogFailure();

	void ClearAuditLogFailure();

	void ReportPendingConflicts(int openConflictCount);

	Task NotifyUserAsync(
		LocalizedText title,
		LocalizedText message,
		NotificationSeverity severity,
		CancellationToken cancellationToken = default);
}
