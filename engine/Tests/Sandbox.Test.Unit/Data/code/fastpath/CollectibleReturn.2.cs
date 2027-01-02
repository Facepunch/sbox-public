using System.IO;

namespace TestPackage;

public class Program : CompilingTests.IProgram
{
	public int Main( StringWriter output )
	{
		output.Write( GetResult().Message );
		return 0;
	}

	// The tuple belongs to CoreLib, but its second type argument belongs to this package.
	(string Message, Program Owner) GetResult() => ("Hello World!", this);
}
