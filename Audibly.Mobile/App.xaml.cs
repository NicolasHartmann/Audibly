using Microsoft.Extensions.DependencyInjection;

namespace Audibly.Mobile;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		var window = new Window(new AppShell());
		// going to the background is the last reliable moment before Android may end the process
		window.Stopped += async (_, _) =>
		{
			try
			{
				if (Playback() is { } playback)
				{
					playback.IsInForeground = false;
					await playback.FlushAsync();
				}
			}
			catch (Exception e)
			{
				System.Diagnostics.Debug.WriteLine("[App] flush failed: " + e);
			}
		};
		// back in front: another device may have moved on in the open book meanwhile
		window.Resumed += async (_, _) =>
		{
			try
			{
				if (Playback() is not { } playback) return;
				playback.IsInForeground = true;
				await playback.CheckOtherDevicesAsync();
			}
			catch (Exception e)
			{
				System.Diagnostics.Debug.WriteLine("[App] sync check failed: " + e);
			}
		};
		return window;
	}

	private Services.PlaybackCoordinator? Playback() =>
		Handler?.MauiContext?.Services.GetService<Services.PlaybackCoordinator>();
}