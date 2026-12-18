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
	private List<LinkedCancellationRegistration>? linkedRegistrations;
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

	/// <summary>Drops a registration added by <see cref="TryArmEnumeration"/>.</summary>
	/// <param name="queued">The delegate previously passed to <see cref="TryArmEnumeration"/>.</param>
	internal void DetachLinkedCancellation(Action queued)
	{
		lock (this.gate)
		{
			if (this.linkedRegistrations is null)
			{
				return;
			}

			for (int i = this.linkedRegistrations.Count - 1; i >= 0; i--)
			{
				if (this.linkedRegistrations[i].Queued == queued)
				{
					this.linkedRegistrations.RemoveAt(i);
				}
			}
		}
	}

	/// <summary>
	/// Holds the source for a prefetched iterator and makes a later <see cref="Cancel"/> leave the caller's stack.
	/// The hook is registered under the same lock that <see cref="Cancel"/> uses to copy its callbacks,
	/// so a cancel cannot snapshot an empty list and then miss this iterator.
	/// </summary>
	/// <param name="queued">
	/// Invoked on the <see cref="Cancel"/> caller before cancellation is queued.
	/// Must not wait. Disposal uses it to notice that cancellation has started.
	/// </param>
	/// <param name="begin">
	/// Invoked on the cancel worker immediately before <see cref="CancellationTokenSource.Cancel()"/>.
	/// Disposing the returned value runs after that call returns.
	/// </param>
	/// <returns>
	/// <see langword="false"/> when cancellation has already started on the caller's stack,
	/// so the iterator must not attach callbacks to <see cref="Token"/> from this call.
	/// </returns>
	internal bool TryArmEnumeration(Action queued, Func<IDisposable> begin)
	{
		lock (this.gate)
		{
			if (this.cancelStarted && !this.enumerationArmed)
			{
				return false;
			}

			this.remaining++;
			this.enumerationArmed = true;
			this.linkedRegistrations ??= new List<LinkedCancellationRegistration>(1);
			this.linkedRegistrations.Add(new LinkedCancellationRegistration(queued, begin));
			return true;
		}
	}

	/// <summary>
	/// Cancels the request.
	/// An armed iterator is canceled from the thread pool so a callback cannot block connection shutdown.
	/// The source stays alive until those callbacks return.
	/// </summary>
	internal void Cancel()
	{
		LinkedCancellationRegistration[]? registrations;
		bool queue;
		lock (this.gate)
		{
			if (this.cancelStarted)
			{
				return;
			}

			this.cancelStarted = true;
			queue = this.enumerationArmed;
			registrations = this.linkedRegistrations?.ToArray();
		}

		// Synchronous and non-blocking. A waiter can observe that cancellation has been requested
		// before this method returns, including when the actual Cancel runs later on the pool.
		if (registrations is not null)
		{
			for (int i = 0; i < registrations.Length; i++)
			{
				registrations[i].Queued();
			}
		}

		if (!queue)
		{
			this.CancelCore(registrations);
			return;
		}

		try
		{
			ThreadPool.QueueUserWorkItem(
				static state =>
				{
					CancelWork work = (CancelWork)state!;
					work.Owner.CancelCore(work.Registrations);
				},
				new CancelWork(this, registrations));
		}
		catch (NotSupportedException)
		{
			// The pool is unavailable during shutdown. Running here is the only way the iterator still observes cancellation.
			this.CancelCore(registrations);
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

	private void CancelCore(LinkedCancellationRegistration[]? registrations)
	{
		IDisposable[]? scopes = null;
		try
		{
			if (registrations is { Length: > 0 })
			{
				scopes = new IDisposable[registrations.Length];
				for (int i = 0; i < registrations.Length; i++)
				{
					try
					{
						// Cancels a compiler-linked source before this source's callbacks run, so a callback
						// registered ahead of the compiler link cannot keep the iterator's token uncanceled.
						scopes[i] = registrations[i].Begin();
					}
					catch (Exception ex) when (ex is NotSupportedException or OutOfMemoryException or ThreadStartException)
					{
						// The linked source could not be canceled ahead of the request. Cancel the request anyway.
					}
				}
			}

			try
			{
#pragma warning disable VSTHRD103 // CancelAsync is unavailable on all target frameworks.
				this.source.Cancel();
#pragma warning restore VSTHRD103
			}
			catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
			{
				// The source may already have been released, or a callback may have thrown after cancellation was signaled.
			}
		}
		finally
		{
			if (scopes is not null)
			{
				for (int i = scopes.Length - 1; i >= 0; i--)
				{
					scopes[i]?.Dispose();
				}
			}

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

	/// <summary>One prefetched iterator's hooks around cancellation of the shared request source.</summary>
	/// <param name="queued">The non-blocking notification.</param>
	/// <param name="begin">The scope that starts before <see cref="CancellationTokenSource.Cancel()"/>.</param>
	private readonly struct LinkedCancellationRegistration(Action queued, Func<IDisposable> begin)
	{
		/// <summary>Gets the delegate invoked before cancellation is queued.</summary>
		internal Action Queued { get; } = queued;

		/// <summary>Gets the delegate invoked immediately before the request source is canceled.</summary>
		internal Func<IDisposable> Begin { get; } = begin;
	}

	/// <summary>State for a queued <see cref="CancelCore"/>.</summary>
	/// <param name="owner">The request cancellation.</param>
	/// <param name="registrations">The hooks copied when cancellation was requested.</param>
	private sealed class CancelWork(InboundRequestCancellation owner, LinkedCancellationRegistration[]? registrations)
	{
		/// <summary>Gets the request cancellation.</summary>
		internal InboundRequestCancellation Owner { get; } = owner;

		/// <summary>Gets the hooks that were registered when cancellation started.</summary>
		internal LinkedCancellationRegistration[]? Registrations { get; } = registrations;
	}
}
