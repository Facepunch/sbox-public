namespace Sandbox;

public static class CompilerExtensions
{
	/// <summary>
	/// Add a reference to the "<c>toolbase</c>" package.
	/// </summary>
	public static void AddToolBaseReference( this Compiler compiler )
	{
		compiler.AddReference( "package.toolbase" );
	}

	/// <summary>
	/// Add a reference to the given compiler.
	/// </summary>
	public static void AddReference( this Compiler compiler, Compiler reference )
	{
		compiler.AddReference( reference.AssemblyName );
	}
}
