using System.Diagnostics;

namespace StreamDeckConnector;

/// <summary>Tells whether the official Elgato Stream Deck app runs, which also drives the decks.</summary>
public interface IElgatoApp
{
	bool IsRunning();
}

public sealed class ElgatoApp : IElgatoApp
{
	private readonly string[] _processNames;

	public ElgatoApp()
		: this(DefaultProcessNames())
	{
	}

	public ElgatoApp(IEnumerable<string> processNames)
	{
		ArgumentNullException.ThrowIfNull(processNames);
		_processNames = [.. processNames];
	}

	public bool IsRunning()
	{
		foreach (var name in _processNames)
		{
			Process[] processes;
			try
			{
				processes = Process.GetProcessesByName(name);
			}
			catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
			{
				continue;
			}

			var running = processes.Length > 0;
			foreach (var process in processes)
			{
				process.Dispose();
			}

			if (running)
			{
				return true;
			}
		}

		return false;
	}

	// Only the names are compared. Elgato ships no Linux app.
	private static string[] DefaultProcessNames()
	{
		if (OperatingSystem.IsWindows())
		{
			return ["StreamDeck"];
		}

		if (OperatingSystem.IsMacOS())
		{
			return ["Stream Deck"];
		}

		return [];
	}
}
