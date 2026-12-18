// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.VisualStudio.Threading;
using Nerdbank.Streams;

namespace Nerdbank.JsonRpc.Tests;

/// <summary>
/// Reproduces the send-after-disconnect ordering from
/// <see href="https://github.com/microsoft/vs-streamjsonrpc/issues/1613">vs-streamjsonrpc#1613</see>.
/// </summary>
public class SendAfterDisconnectTests : TestBase
{
	private const string SendFailureMessage = "send failed after the remote party left";

	/// <summary>Verifies a direct request leaves no unobserved fault when its send fails after disconnect.</summary>
	[Test]
	[NotInParallel(nameof(SendAfterDisconnectTests))]
	public void DirectSendFailureAfterDisconnectDoesNotRaiseUnobservedTaskException()
		=> this.AssertNoUnobservedTaskException(this.ReproduceDirect);

	/// <summary>Verifies each batched request leaves no unobserved fault when the batch send fails after disconnect.</summary>
	[Test]
	[NotInParallel(nameof(SendAfterDisconnectTests))]
	public void BatchSendFailureAfterDisconnectDoesNotRaiseUnobservedTaskException()
		=> this.AssertNoUnobservedTaskException(this.ReproduceBatch);

	private void AssertNoUnobservedTaskException(Action<CancellationToken, ReproductionFaults> reproduce)
	{
		ReproductionFaults faults = new();
		ConcurrentBag<Exception> unobserved = [];
		void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
		{
			// Forced collection also finalizes tasks left by earlier tests. Only this reproduction's exceptions count.
			if (!faults.Owns(args.Exception))
			{
				return;
			}

			args.SetObserved();
			unobserved.Add(args.Exception);
		}

		TaskScheduler.UnobservedTaskException += OnUnobserved;
		try
		{
			reproduce(this.TimeoutToken, faults);
			for (int i = 0; i < 3; i++)
			{
				GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
				GC.WaitForPendingFinalizers();
			}

			if (!unobserved.IsEmpty)
			{
				Assert.Fail("Unobserved task exception:" + Environment.NewLine + string.Join(Environment.NewLine + Environment.NewLine, unobserved));
			}
		}
		finally
		{
			TaskScheduler.UnobservedTaskException -= OnUnobserved;
		}
	}

	/// <summary>
	/// Holds the outbound write that the request is still awaiting, completes input, waits for disconnect, then fails that write.
	/// </summary>
	/// <remarks>Not inlined so the request task is unreachable before the caller collects unobserved tasks.</remarks>
	[MethodImpl(MethodImplOptions.NoInlining)]
	private void ReproduceDirect(CancellationToken cancellationToken, ReproductionFaults faults)
	{
		(IDuplexPipe local, IDuplexPipe peer) = FullDuplexStream.CreatePipePair();
		GatedSendChannel channel = new(local);
		IOException sendFailure = new(SendFailureMessage);
		faults.Own(sendFailure);
		using JsonRpc rpc = new(channel);
		try
		{
			rpc.Start();
			Task request = rpc.RequestAsync("initialize", default, CancellationToken.None).AsTask();
			this.Wait(channel.SendStarted.Task, cancellationToken);
			peer.Output.Complete();
			EndOfStreamException completionError = Assert.Throws<EndOfStreamException>(() => this.Wait(rpc.Completion, cancellationToken));
			faults.Own(completionError);
			Assert.Contains("1 pending outbound requests", completionError.Message);
			channel.Fail(sendFailure);
			IOException requestError = Assert.Throws<IOException>(() => this.Wait(request, cancellationToken));
			Assert.Same(sendFailure, requestError);
		}
		finally
		{
			this.Release(channel, sendFailure, peer);
		}
	}

	/// <summary>
	/// Holds the batch write, completes input, waits for disconnect to fault each entry, then fails that write.
	/// </summary>
	/// <remarks>Not inlined so each request task is unreachable before the caller collects unobserved tasks.</remarks>
	[MethodImpl(MethodImplOptions.NoInlining)]
	private void ReproduceBatch(CancellationToken cancellationToken, ReproductionFaults faults)
	{
		(IDuplexPipe local, IDuplexPipe peer) = FullDuplexStream.CreatePipePair();
		GatedSendChannel channel = new(local);
		IOException sendFailure = new(SendFailureMessage);
		faults.Own(sendFailure);
		using JsonRpc rpc = new(channel);
		try
		{
			rpc.Start();
			using JsonRpcBatch batch = rpc.CreateBatch();
			Task first = batch.RequestAsync("first", default, CancellationToken.None).AsTask();
			Task second = batch.RequestAsync("second", default, CancellationToken.None).AsTask();
			Task send = batch.SendAsync(CancellationToken.None).AsTask();
			this.Wait(channel.SendStarted.Task, cancellationToken);
			peer.Output.Complete();
			EndOfStreamException completionError = Assert.Throws<EndOfStreamException>(() => this.Wait(rpc.Completion, cancellationToken));
			faults.Own(completionError);
			Assert.Contains("2 pending outbound requests", completionError.Message);
			channel.Fail(sendFailure);
			EndOfStreamException firstError = Assert.Throws<EndOfStreamException>(() => this.Wait(first, cancellationToken));
			EndOfStreamException secondError = Assert.Throws<EndOfStreamException>(() => this.Wait(second, cancellationToken));
			IOException sendError = Assert.Throws<IOException>(() => this.Wait(send, cancellationToken));
			Assert.Same(completionError, firstError);
			Assert.Same(completionError, secondError);
			Assert.Same(sendFailure, sendError);
		}
		finally
		{
			this.Release(channel, sendFailure, peer);
		}
	}

	private void Release(GatedSendChannel channel, Exception sendFailure, IDuplexPipe peer)
	{
		channel.Fail(sendFailure);
		try
		{
			peer.Output.Complete();
		}
		catch (InvalidOperationException)
		{
		}

		try
		{
			peer.Input.Complete();
		}
		catch (InvalidOperationException)
		{
		}

		this.Wait(channel.DisposeAsync());
	}

	/// <summary>Blocks until a task completes, preserving the caller's stack so the repro can drop its tasks before GC.</summary>
	private void Wait(Task task, CancellationToken cancellationToken)
	{
#pragma warning disable VSTHRD002 // Synchronous completion is required so the repro's tasks are not rooted by an async state machine during GC.
		task.WithCancellation(cancellationToken).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
	}

	/// <summary>Blocks until disposal completes.</summary>
	private void Wait(ValueTask task)
	{
#pragma warning disable VSTHRD002 // Synchronous completion is required so the repro's tasks are not rooted by an async state machine during GC.
		task.AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
	}

	/// <summary>The disconnect and send exceptions produced by one reproduction.</summary>
	/// <remarks>Unobserved-task checks match these instances, so faults from other tests in the process are left alone.</remarks>
	private sealed class ReproductionFaults
	{
		private readonly ConcurrentBag<Exception> faults = [];

		internal void Own(Exception exception) => this.faults.Add(exception);

		internal bool Owns(Exception exception)
		{
			HashSet<Exception> seen = [];
			return this.Contains(exception, seen);
		}

		private bool Contains(Exception exception, HashSet<Exception> seen)
		{
			if (!seen.Add(exception))
			{
				return false;
			}

			foreach (Exception fault in this.faults)
			{
				if (ReferenceEquals(exception, fault))
				{
					return true;
				}
			}

			if (exception is AggregateException aggregate)
			{
				foreach (Exception inner in aggregate.InnerExceptions)
				{
					if (this.Contains(inner, seen))
					{
						return true;
					}
				}
			}
			else if (exception.InnerException is not null)
			{
				return this.Contains(exception.InnerException, seen);
			}

			return false;
		}
	}

	/// <summary>Accepts one outbound message only when the test releases it, while input remains an ordinary pipe.</summary>
	private sealed class GatedSendChannel : JsonRpcPipeChannel
	{
		private readonly GatedWriter gatedWriter = new();

		internal GatedSendChannel(IDuplexPipe pipe)
			: base(pipe, CreateInboundChannel(null), CreateOutboundChannel(null))
		{
			this.Writer = this.gatedWriter;
		}

		public override JsonRpcEncoding Encoding => JsonRpcEncoding.MessagePack;

		public override JsonRpcSerializer Serializer { get; } = new MessagePackSerializerPlugin(JsonRpcMessagePackChannel.DefaultSerializer);

		internal TaskCompletionSource<bool> SendStarted => this.gatedWriter.SendStarted;

		internal void Fail(Exception exception) => this.gatedWriter.Fail(exception);

		protected override async IAsyncEnumerable<JsonRpcMessage> ReceiveMessagesAsync(PipeReader reader, [EnumeratorCancellation] CancellationToken cancellationToken)
		{
			while (true)
			{
				ReadResult read = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
				reader.AdvanceTo(read.Buffer.End);
				if (read.IsCompleted)
				{
					yield break;
				}
			}
		}

		protected override ValueTask SendMessageAsync(PipeWriter writer, JsonRpcMessage message, CancellationToken cancellationToken)
			=> default;

		private sealed class GatedWriter : ChannelWriter<JsonRpcMessage>
		{
			private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

			public TaskCompletionSource<bool> SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

			public override bool TryComplete(Exception? error = null) => true;

			public override bool TryWrite(JsonRpcMessage item) => false;

			public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) => new(true);

			public override async ValueTask WriteAsync(JsonRpcMessage item, CancellationToken cancellationToken = default)
			{
				this.SendStarted.TrySetResult(true);
				await this.completion.Task.ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
			}

			internal void Fail(Exception exception) => this.completion.TrySetException(exception);
		}
	}
}
