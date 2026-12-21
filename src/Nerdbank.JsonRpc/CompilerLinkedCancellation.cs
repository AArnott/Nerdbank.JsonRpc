// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#if !NET || NETFRAMEWORK
using System.Reflection;
#endif

namespace Nerdbank.JsonRpc;

/// <summary>
/// Cancels a compiler-linked <see cref="CancellationTokenSource"/> so one blocking callback
/// cannot prevent the async iterator from observing cancellation.
/// </summary>
internal static class CompilerLinkedCancellation
{
#if !NET || NETFRAMEWORK
	private const int NotCanceledState = 1;
	private const int NotifyingState = 2;
	private const int NotifyingCompleteState = 3;

	private static bool UseConcurrentCallbacks =>
#if NETFRAMEWORK
		true;
#else
		typeof(CancellationTokenSource).Assembly.GetName().Name == "mscorlib";
#endif
#endif

	/// <summary>
	/// Cancels <paramref name="linked"/> and runs its callbacks.
	/// </summary>
	/// <param name="linked">The compiler-created linked source.</param>
	/// <remarks>
	/// <see cref="CancellationTokenSource.Cancel()"/> runs callbacks one at a time.
	/// On .NET Framework those callbacks are stored by registering thread, not in last-in first-out order.
	/// An iterator callback that waits for <see langword="finally"/> can therefore run before
	/// <see cref="Task.Delay(int, CancellationToken)"/> is resumed. Disposal waits for the in-flight move,
	/// and the move waits for that delay, so both stay stuck.
	/// Core runtimes invoke callbacks last-registered first, which resumes the delay before earlier callbacks.
	/// </remarks>
	internal static void Cancel(CancellationTokenSource linked)
	{
#if !NET || NETFRAMEWORK
		if (UseConcurrentCallbacks && TryCancelWithoutBlockingCallbacks(linked))
		{
			return;
		}
#endif

		linked.Cancel();
	}

#if !NET || NETFRAMEWORK
	/// <summary>
	/// Marks <paramref name="linked"/> canceled and runs its callbacks concurrently.
	/// </summary>
	/// <param name="linked">The source to cancel.</param>
	/// <returns><see langword="true"/> when this path canceled the source.</returns>
	private static bool TryCancelWithoutBlockingCallbacks(CancellationTokenSource linked)
	{
		bool markedCanceled = false;
		try
		{
			FieldInfo? stateField = GetField(linked, "_state", "m_state");
			FieldInfo? listsField = GetField(linked, "_registeredCallbacksLists", "m_registeredCallbacksLists");
			FieldInfo? kernelField = GetField(linked, "_kernelEvent", "m_kernelEvent");
			if (stateField is null || listsField is null || kernelField is null)
			{
				return false;
			}

			if (linked.IsCancellationRequested)
			{
				return true;
			}

			// Force the wait handle into existence so disposal waiters observe the flag.
			_ = linked.Token.WaitHandle;

			int currentState = (int)stateField.GetValue(linked)!;
			if (currentState != NotCanceledState)
			{
				return true;
			}

			// Once this source is marked canceled, falling back to Cancel() would skip callbacks.
			stateField.SetValue(linked, NotifyingState);
			markedCanceled = true;
			if (kernelField.GetValue(linked) is ManualResetEvent kernel)
			{
				kernel.Set();
			}

			List<CallbackInvocation> callbacks = SnapshotCallbacks(listsField.GetValue(linked));
			listsField.SetValue(linked, null);

			if (callbacks.Count == 0)
			{
				stateField.SetValue(linked, NotifyingCompleteState);
				return true;
			}

			CallbackBatch batch = new(callbacks.Count);
			foreach (CallbackInvocation callback in callbacks)
			{
				ThreadPool.QueueUserWorkItem(static state => ((CallbackBatch)state!).RunOne(), batch.Add(callback));
			}

			batch.Wait();
			stateField.SetValue(linked, NotifyingCompleteState);
			batch.ThrowIfFailed();
			return true;
		}
		catch (Exception ex) when (ex is not AggregateException)
		{
			return markedCanceled || linked.IsCancellationRequested;
		}
	}

	private static FieldInfo? GetField(CancellationTokenSource linked, string monoName, string frameworkName)
	{
		for (Type? type = linked.GetType(); type is not null; type = type.BaseType)
		{
			FieldInfo? field = type.GetField(monoName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
				?? type.GetField(frameworkName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			if (field is not null)
			{
				return field;
			}
		}

		return null;
	}

	private static List<CallbackInvocation> SnapshotCallbacks(object? lists)
	{
		List<CallbackInvocation> callbacks = new();
		if (lists is not Array array)
		{
			return callbacks;
		}

		foreach (object? list in array)
		{
			if (list is null)
			{
				continue;
			}

			object? fragment = list.GetType().GetMethod("get_Tail", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(list, null);
			while (fragment is not null)
			{
				Type fragmentType = fragment.GetType();
				int length = (int)fragmentType.GetMethod("get_Length", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(fragment, null)!;
				MethodInfo getter = fragmentType.GetMethod("get_Item", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
				for (int i = length - 1; i >= 0; i--)
				{
					object? info = getter.Invoke(fragment, new object[] { i });
					if (info is not null)
					{
						callbacks.Add(CallbackInvocation.From(info));
					}
				}

				fragment = fragmentType.GetMethod("get_Prev", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(fragment, null);
			}
		}

		return callbacks;
	}

	private readonly struct CallbackInvocation
	{
		private readonly Action<object?> callback;
		private readonly object? state;
		private readonly ExecutionContext? executionContext;
		private readonly SynchronizationContext? synchronizationContext;

		private CallbackInvocation(Action<object?> callback, object? state, ExecutionContext? executionContext, SynchronizationContext? synchronizationContext)
		{
			this.callback = callback;
			this.state = state;
			this.executionContext = executionContext;
			this.synchronizationContext = synchronizationContext;
		}

		internal static CallbackInvocation From(object info)
		{
			object callbackField = GetFieldValue(info, "Callback", "m_callback")!;
			object? state = GetFieldValue(info, "StateForCallback", "m_stateForCallback");
			Action<object?> callback = callbackField as Action<object?> ?? (_ => ((Action)callbackField)());
			ExecutionContext? executionContext = GetFieldValue(info, "TargetExecutionContext", "m_executionContext") as ExecutionContext;
			SynchronizationContext? synchronizationContext = GetFieldValue(info, "TargetSyncContext", "m_syncContext") as SynchronizationContext;
			return new CallbackInvocation(callback, state, executionContext, synchronizationContext);
		}

		internal void Invoke()
		{
			if (this.synchronizationContext is not null)
			{
#pragma warning disable VSTHRD001 // Matches CancellationTokenSource.Cancel, which uses Send for captured contexts.
				this.synchronizationContext.Send(static state => ((CallbackInvocation)state!).InvokeCore(), this);
#pragma warning restore VSTHRD001
				return;
			}

			this.InvokeCore();
		}

		private static object? GetFieldValue(object info, string monoName, string frameworkName)
		{
			Type type = info.GetType();
			FieldInfo? field = type.GetField(monoName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
				?? type.GetField(frameworkName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			return field?.GetValue(info);
		}

		private void InvokeCore()
		{
			if (this.executionContext is not null)
			{
				ExecutionContext.Run(
					this.executionContext,
					static state =>
					{
						CallbackInvocation invocation = (CallbackInvocation)state!;
						invocation.callback(invocation.state);
					},
					this);
				return;
			}

			this.callback(this.state);
		}
	}

	private sealed class CallbackBatch
	{
		private readonly ManualResetEvent finished;
		private readonly object gate = new();
		private readonly Queue<CallbackInvocation> pending = new();
		private List<Exception>? exceptions;
		private int remaining;

		internal CallbackBatch(int remaining)
		{
			this.remaining = remaining;
			this.finished = new ManualResetEvent(remaining == 0);
		}

		internal CallbackBatch Add(CallbackInvocation callback)
		{
			lock (this.gate)
			{
				this.pending.Enqueue(callback);
			}

			return this;
		}

		internal void RunOne()
		{
			CallbackInvocation callback;
			lock (this.gate)
			{
				callback = this.pending.Dequeue();
			}

			try
			{
				callback.Invoke();
			}
			catch (Exception ex)
			{
				lock (this.gate)
				{
					this.exceptions ??= new List<Exception>();
					this.exceptions.Add(ex);
				}
			}
			finally
			{
				if (Interlocked.Decrement(ref this.remaining) == 0)
				{
					this.finished.Set();
				}
			}
		}

		internal void Wait() => this.finished.WaitOne();

		internal void ThrowIfFailed()
		{
			if (this.exceptions is { Count: > 0 })
			{
				throw new AggregateException(this.exceptions);
			}
		}
	}
#endif
}
