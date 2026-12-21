// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Nerdbank.JsonRpc;

/// <summary>
/// The cancellation source for one inbound request.
/// A prefetched async iterator keeps a lease so the source outlives the request that created it
/// and can still be canceled when the connection drops.
/// </summary>
internal sealed class InboundRequestCancellation
{
	private readonly CancellationTokenSource source = new();
	private readonly object gate = new();
	private List<Action>? beforeCancel;
	private int remaining = 1;
	private bool enumerationArmed;
	private volatile bool cancelStarted;
	private bool cancelFinished;
	private bool disposeRequested;

	/// <summary>Gets the source canceled when the request or a surviving iterator is canceled.</summary>
	internal CancellationTokenSource Source => this.source;

	/// <summary>Gets the token handed to the target method.</summary>
	internal CancellationToken Token => this.source.Token;

	/// <summary>
	/// Gets a value indicating whether <see cref="Cancel"/> has started.
	/// The token can still be clear: a compiler-linked source is canceled first, and an iterator
	/// waiting on that source can throw before this source's <see cref="CancellationTokenSource.Cancel()"/>.
	/// </summary>
	internal bool HasCancelStarted => this.cancelStarted;

	/// <summary>
	/// Holds the source for a prefetched iterator and makes a later <see cref="Cancel"/> leave the caller's stack.
	/// </summary>
	/// <returns>
	/// <see langword="false"/> when cancellation has already started on the caller's stack,
	/// so the iterator must not attach callbacks to <see cref="Token"/> from this call.
	/// </returns>
	internal bool TryArmEnumeration()
	{
		lock (this.gate)
		{
			if (this.cancelStarted && !this.enumerationArmed)
			{
				return false;
			}

			this.remaining++;
			this.enumerationArmed = true;
			return true;
		}
	}

	/// <summary>
	/// Registers work that runs immediately before this request's <see cref="CancellationTokenSource.Cancel()"/>.
	/// A prefetched iterator uses it to cancel the compiler-linked token first, so a callback registered on
	/// <see cref="Token"/> cannot keep that linked token uncanceled.
	/// </summary>
	/// <param name="beforeCancel">
	/// The work to run. It must not wait for a callback registered on <see cref="Token"/>.
	/// </param>
	internal void AttachBeforeCancel(Action beforeCancel)
	{
		lock (this.gate)
		{
			this.beforeCancel ??= new List<Action>(1);
			this.beforeCancel.Add(beforeCancel);
		}
	}

	/// <summary>Removes a delegate previously passed to <see cref="AttachBeforeCancel"/>.</summary>
	/// <param name="beforeCancel">The delegate to remove.</param>
	internal void DetachBeforeCancel(Action beforeCancel)
	{
		lock (this.gate)
		{
			this.beforeCancel?.Remove(beforeCancel);
		}
	}

	/// <summary>
	/// Cancels the request.
	/// An armed iterator is canceled from the thread pool so a callback cannot block connection shutdown.
	/// The source stays alive until those callbacks return.
	/// </summary>
	internal void Cancel()
	{
		bool queue;
		lock (this.gate)
		{
			if (this.cancelStarted)
			{
				return;
			}

			this.cancelStarted = true;
			queue = this.enumerationArmed;
		}

		if (!queue)
		{
			this.CancelCore();
			return;
		}

		try
		{
			ThreadPool.QueueUserWorkItem(static state => ((InboundRequestCancellation)state!).CancelCore(), this);
		}
		catch (NotSupportedException)
		{
			// The pool is unavailable during shutdown. Running here is the only way the iterator still observes cancellation.
			this.CancelCore();
		}
	}

	/// <summary>Drops one lease and disposes the source when none remain.</summary>
	internal void Release()
	{
		bool disposeNow = false;
		lock (this.gate)
		{
			if (this.remaining == 0)
			{
				return;
			}

			this.remaining--;
			if (this.remaining > 0)
			{
				return;
			}

			if (this.cancelStarted && !this.cancelFinished)
			{
				this.disposeRequested = true;
				return;
			}

			disposeNow = true;
		}

		if (disposeNow)
		{
			this.source.Dispose();
		}
	}

	private void CancelCore()
	{
		Action[]? hooks;
		lock (this.gate)
		{
			hooks = this.beforeCancel?.ToArray();
		}

		try
		{
			if (hooks is not null)
			{
				for (int i = 0; i < hooks.Length; i++)
				{
					try
					{
						// Cancels a compiler-linked source before this source's callbacks run.
						hooks[i]();
					}
					catch (Exception ex) when (ex is NotSupportedException or OutOfMemoryException or ObjectDisposedException)
					{
						// The linked source could not be canceled ahead of the request. Cancel the request anyway.
					}
				}
			}

#pragma warning disable VSTHRD103 // CancelAsync is unavailable on all target frameworks.
			this.source.Cancel();
#pragma warning restore VSTHRD103
		}
		catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
		{
			// The source may already have been released, or a callback may have thrown after cancellation was signaled.
		}
		finally
		{
			bool disposeNow = false;
			lock (this.gate)
			{
				this.cancelFinished = true;
				if (this.disposeRequested)
				{
					disposeNow = true;
				}
			}

			if (disposeNow)
			{
				this.source.Dispose();
			}
		}
	}
}
