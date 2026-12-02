using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Widgets;
using WaveLinkBridgeUnofficial.Widgets;

namespace WaveLinkBridgeUnofficial;

/// <summary>
/// The "Soundboard sound" widget type (see <see cref="SoundWidget"/>): registered with the host, then
/// drawn, previewed and configured through this plugin's own UI sessions.
/// <see cref="ProviderName"/> is shared with the profile provider.
/// </summary>
public sealed partial class PluginIntegration : IWidgetTypeProvider, IUiProvider
{
	private SoundWidget? _soundWidget;

	private SoundWidget SoundWidget => _soundWidget ??= new SoundWidget(_client, _logger);

	public IReadOnlyList<WidgetTypeDescriptor> GetWidgetTypes() => [SoundWidget.Descriptor()];

	/// <summary>Registering again under the same local id updates the type; placed widgets keep working.</summary>
	public async Task InitializeAsync(IWidgetTypeProviderContext context, CancellationToken cancellationToken)
	{
		try
		{
			var registration = await context.RegisterWidgetTypeAsync(SoundWidget.Descriptor(), cancellationToken).ConfigureAwait(false);
			SoundWidget.QualifiedTypeId = registration.WidgetTypeId;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			_logger.Warning(ex, "The Soundboard sound widget type could not be registered.");
		}
	}

	public IReadOnlyList<UiSurfaceDeclaration> Surfaces => SoundWidget.Surfaces;

	public Task<IUiSession?> CreateSessionAsync(UiSessionRequest request, CancellationToken cancellationToken)
	{
		try
		{
			return Task.FromResult(SoundWidget.CreateSession(request.Surface));
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "A Soundboard sound widget surface could not be opened.");
			return Task.FromResult<IUiSession?>(null);
		}
	}
}
