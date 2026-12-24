using System.Threading;

namespace Sandbox;

public abstract partial class Component
{
	/// <summary>
	/// A <see cref="Component"/> with this interface can react to network events.
	/// </summary>
	public interface INetworkListener
	{
		/// <summary>
		/// Called on the host when someone wants to join, before <see cref="AcceptConnection"/>. They wait on their
		/// loading screen until this is done, so a full dedicated server can let them queue. They already have the game
		/// by then, but aren't in <see cref="Connection.All"/> yet and get nothing of what happens in it.
		/// If the server is still full when this is done, they're refused.
		/// Tell them what they're waiting for with <see cref="Connection.SetJoinStatus"/>.
		/// </summary>
		/// <param name="channel"></param>
		/// <param name="left">Cancelled when they give up or lose connection.</param>
		Task OnConnecting( Connection channel, CancellationToken left )
		{
			return System.Threading.Tasks.Task.CompletedTask;
		}

		/// <summary>
		/// Called on the host to decide whether to accept a <see cref="Connection"/>. If any <see cref="Component"/>
		/// that implements this returns false, the connection will be denied.
		/// </summary>
		/// <param name="channel"></param>
		/// <param name="reason">The reason to display to the client.</param>
		bool AcceptConnection( Connection channel, ref string reason )
		{
			return true;
		}

		/// <summary>
		/// Called when someone joins the server. This will only be called for the host.
		/// </summary>
		void OnConnected( Connection channel )
		{

		}

		/// <summary>
		/// Called when someone leaves the server. This will only be called for the host.
		/// </summary>
		void OnDisconnected( Connection channel )
		{

		}

		/// <summary>
		/// Called when someone is all loaded and entered the game. This will only be called for the host.
		/// </summary>
		void OnActive( Connection channel )
		{

		}

		/// <summary>
		/// The host left and you are the new host. The scene is already rebuilt from their snapshot;
		/// <see cref="OnDisconnected"/> for them follows.
		/// </summary>
		void OnBecameHost( Connection previousHost )
		{

		}

		/// <summary>
		/// Another player took over as host and the scene was rebuilt from their snapshot. The new
		/// host gets <see cref="OnBecameHost"/> instead.
		/// </summary>
		void OnHostChanged( Connection previousHost, Connection newHost )
		{

		}
	}
}
