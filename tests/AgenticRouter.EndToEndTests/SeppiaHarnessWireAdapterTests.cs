using System.Text;
using System.Text.Json.Nodes;
using AgenticRouter.Api.Providers;

namespace AgenticRouter.EndToEndTests;

[TestClass]
public sealed class SeppiaHarnessWireAdapterTests
{
  [TestMethod]
  [DataRow(true, "finish_reason\":\"stop", false)]
  [DataRow(true, "partial output", true)]
  [DataRow(false, "final output", false)]
  public async Task ClosesWorkerOnlyIfClientCancelsBeforeProviderCompletes(
    bool streaming, string disconnectAt, bool shouldStopWorker)
  {
    const string sse = """
      data: {"choices":[{"delta":{"content":"partial output"},"finish_reason":null}]}

      data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

      data: [DONE]

      """;
    const string json = """{"choices":[{"message":{"content":"final output"},"finish_reason":"stop"}]}""";
    using var cancellation = new CancellationTokenSource();
    using var input = new MemoryStream(Encoding.UTF8.GetBytes(streaming ? sse : json));
    using var output = new DisconnectingOutput(disconnectAt, cancellation);
    var adapter = new SeppiaHarnessWireAdapter("/v1/chat/completions",
      new JsonObject { ["stream"] = streaming });
    var stopped = false;
    var reservation = new TestReservation();
    await using (var lease = new LocalInferenceLease(reservation, "test", null, () =>
    {
      stopped = true;
      return ValueTask.CompletedTask;
    }))
    {
      lease.BeginInference(cancellation.Token);
      await Assert.ThrowsAsync<OperationCanceledException>(() => adapter.ForwardAsync(input, output,
        (_, _) => { }, () => 0, lease.CompleteInference, cancellation.Token));
    }

    Assert.AreEqual(shouldStopWorker, stopped);
    Assert.IsTrue(reservation.Released);
  }

  private sealed class DisconnectingOutput(string disconnectAt, CancellationTokenSource cancellation) : MemoryStream
  {
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
      if (Encoding.UTF8.GetString(buffer.Span).Contains(disconnectAt, StringComparison.Ordinal))
        cancellation.Cancel();

      cancellationToken.ThrowIfCancellationRequested();
      return base.WriteAsync(buffer, cancellationToken);
    }
  }

  private sealed class TestReservation : IAsyncDisposable
  {
    public bool Released { get; private set; }

    public ValueTask DisposeAsync()
    {
      Released = true;
      return ValueTask.CompletedTask;
    }
  }
}
