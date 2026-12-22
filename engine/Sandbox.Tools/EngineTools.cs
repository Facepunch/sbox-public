namespace Editor
{

	/// <summary>
	/// Which native tool libraries loaded. A missing one only disables what needs it.
	/// </summary>
	internal static class EngineTools
	{
		static readonly HashSet<string> UnavailableTools = new( System.StringComparer.OrdinalIgnoreCase );

		internal static void SetAvailable( string library )
		{
			UnavailableTools.Remove( library );
		}

		internal static void SetUnavailable( string library )
		{
			UnavailableTools.Add( library );
		}

		internal static bool IsAvailable( string library )
		{
			return !UnavailableTools.Contains( library );
		}

		internal static bool EnsureAvailable( string library )
		{
			if ( !UnavailableTools.Contains( library ) )
			{
				return true;
			}

			EditorUtility.DisplayDialog( "Editor Unavailable", GetUnavailableMessage() );
			return false;
		}

		internal static string GetUnavailableMessage()
		{
			if ( !System.OperatingSystem.IsWindows() )
			{
				return "Native tools aren't supported on non-Windows builds.";
			}

			return "The native editor library couldn't be loaded.";
		}
	}
}
