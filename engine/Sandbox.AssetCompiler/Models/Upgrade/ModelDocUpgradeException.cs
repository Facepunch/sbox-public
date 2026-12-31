using System;

namespace Sandbox;

public sealed class ModelDocUpgradeException : InvalidOperationException
{
	public ModelDocUpgradeException( string message ) : base( message )
	{
	}
}
