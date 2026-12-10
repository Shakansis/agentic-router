using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (string.Equals(
  Path.GetFileNameWithoutExtension(Environment.ProcessPath),
  "nvidia-smi",
  StringComparison.OrdinalIgnoreCase
))
{
  var memory = args.Any(value => value.Contains("memory.used", StringComparison.Ordinal));
  var usageFile = Path.ChangeExtension(Environment.ProcessPath!, ".gpu-used-mib");
  var used = File.Exists(usageFile) && int.TryParse(await File.ReadAllTextAsync(usageFile), out var usedMiB) ? usedMiB : 0;
  Console.WriteLine("0, GPU-nvidia-4090-fixture, NVIDIA GeForce RTX 4090, 24564" + (memory ? $", {used}" : ""));
  Console.WriteLine("1, GPU-nvidia-2070-fixture, NVIDIA GeForce RTX 2070 SUPER, 8192" + (memory ? ", 0" : ""));
  return;
}

if (args.Length == 2 && args[0] == "rm")
{
  using var client = new HttpClient();
  var removalHost = Environment.GetEnvironmentVariable("OLLAMA_HOST")
    ?? throw new InvalidOperationException("OLLAMA_HOST is required for rm.");
  using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(new Uri(removalHost), "/api/delete"))
  {
    Content = new StringContent(JsonSerializer.Serialize(new { model = args[1] }), Encoding.UTF8, "application/json")
  };
  using var result = await client.SendAsync(request);
  Environment.ExitCode = result.IsSuccessStatusCode ? 0 : 1;
  Console.WriteLine(result.IsSuccessStatusCode ? $"deleted '{args[1]}'" : "removal failed");
  return;
}

if (args.Take(3).SequenceEqual(["models", "list", "--installed"], StringComparer.Ordinal))
{
  Console.WriteLine(await File.ReadAllTextAsync(Path.ChangeExtension(Environment.ProcessPath!, ".strata-catalog.json")));
  return;
}

if (args.SequenceEqual(["--version"], StringComparer.Ordinal)
  && Path.GetFileNameWithoutExtension(Environment.ProcessPath) is var engine
  && engine is "seppia" or "strata")
{
  Console.WriteLine($"{engine} v0.5.0");
  return;
}

var strataServe = args.Length > 1 && args[0] == "serve" && args.Contains("--offline", StringComparer.Ordinal);
var seppiaServe = args.Length > 1 && args[0] == "serve" && args.Contains("--model-id", StringComparer.Ordinal);
if (!strataServe && !seppiaServe && !args.SequenceEqual(["serve"], StringComparer.Ordinal))
{
  Console.Error.WriteLine($"Unexpected fake Ollama arguments: {string.Join(' ', args)}");
  Environment.ExitCode = 2;
  return;
}

var host = strataServe || seppiaServe ? $"http://127.0.0.1:{args[Array.IndexOf(args, "--port") + 1]}"
  : Environment.GetEnvironmentVariable("OLLAMA_HOST") ?? throw new InvalidOperationException("OLLAMA_HOST is required.");
var prefix = host.StartsWith("http", StringComparison.OrdinalIgnoreCase)
  ? host
  : $"http://{host}";
var endpoint = new Uri(prefix, UriKind.Absolute);
var library = Environment.GetEnvironmentVariable("OLLAMA_LLM_LIBRARY") ?? "unknown";
var startupFailurePath = Path.ChangeExtension(
  Environment.ProcessPath!,
  ".startup-failure"
);
if (File.Exists(startupFailurePath))
{
  var failure = await File.ReadAllTextAsync(startupFailurePath);
  File.Delete(startupFailurePath);
  Console.Error.WriteLine(failure);
  Environment.ExitCode = 1;
  return;
}
var startupPlanPath = Path.ChangeExtension(Environment.ProcessPath!, ".startup-plan.json");
var startsPath = Path.ChangeExtension(Environment.ProcessPath!, ".starts");
var readyPath = Path.ChangeExtension(Environment.ProcessPath!, ".ready");
var delayMilliseconds = 0;
if (File.Exists(startupPlanPath))
{
  var plan = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(startupPlanPath))!;
  var attempt = File.Exists(startsPath) ? File.ReadAllLines(startsPath).Length : 0;
  await File.AppendAllTextAsync(startsPath, $"{Environment.ProcessId}{Environment.NewLine}");
  delayMilliseconds = plan[Math.Min(attempt, plan.Length - 1)];
}
_ = EmitBackendAsync();

async Task EmitBackendAsync()
{
  if (delayMilliseconds < 0)
  {
    Console.Error.WriteLine("inference compute id=cpu library=cpu");
    while (!File.Exists(readyPath)) await Task.Delay(50);
  }
  else
  {
    await Task.Delay(delayMilliseconds);
  }
  EmitBackend();
}

void EmitBackend()
{
  if (string.Equals(library, "vulkan", StringComparison.OrdinalIgnoreCase))
  {
    Console.Error.WriteLine(
      "inference compute id=0 library=Vulkan description=\"NVIDIA GeForce RTX 4090\""
    );
    Console.Error.WriteLine(
      "inference compute id=1 library=Vulkan description=\"AMD Radeon RX 7900 XTX\""
    );
  }
  else
  {
    var backend = library.StartsWith("cuda", StringComparison.OrdinalIgnoreCase)
      ? "CUDA"
      : library.StartsWith("rocm", StringComparison.OrdinalIgnoreCase)
        ? "ROCm"
        : library;
    Console.Error.WriteLine($"inference compute id={backend}0 library={backend}");
  }
}
using var listener = new TcpListener(IPAddress.Parse(endpoint.Host), endpoint.Port);
listener.Start();
if (seppiaServe)
{
  await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "seppia-window.json"), JsonSerializer.Serialize(new
  {
    pid = Environment.ProcessId,
    tokens = int.Parse(args[Array.IndexOf(args, "--ctx") + 1])
  }));
}
if (strataServe)
{
  await File.WriteAllTextAsync(args[Array.IndexOf(args, "--ready-file") + 1], JsonSerializer.Serialize(new
  {
    instance_id = "strata-fixture-instance",
    pid = Environment.ProcessId,
    model_id = "alpha:latest",
    bound_port = endpoint.Port,
    model_state = "unloaded"
  }));
}

while (true)
{
  TcpClient client;
  try
  {
    client = await listener.AcceptTcpClientAsync();
  }
  catch (SocketException)
  {
    break;
  }
  _ = HandleSafeClientAsync(client);
}

async Task HandleSafeClientAsync(TcpClient client)
{
  try { await HandleClientAsync(client); }
  catch (Exception exception)
  {
    await File.AppendAllTextAsync(Path.ChangeExtension(Environment.ProcessPath!, ".errors"), exception + "\n");
    client.Dispose();
  }
}

async Task HandleClientAsync(TcpClient client)
{
  await using var stream = client.GetStream();
  using var reader = new StreamReader(
    stream,
    Encoding.ASCII,
    false,
    1024,
    leaveOpen: true
  );
  var requestLine = await reader.ReadLineAsync() ?? string.Empty;
  var contentLength = 0;
  var chunked = false;
  while (await reader.ReadLineAsync() is { Length: > 0 } header)
  {
    if (header.Equals("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)) chunked = true;
    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
    {
      contentLength = int.Parse(header[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }
  }
  var requestPath = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)
    .ElementAtOrDefault(1);
  if (seppiaServe && requestPath == "/v1/models")
  {
    var modelId = args[Array.IndexOf(args, "--model-id") + 1];
    var result = JsonSerializer.SerializeToUtf8Bytes(new { data = new[] { new { id = modelId } } });
    await stream.WriteAsync(Encoding.ASCII.GetBytes(
      $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {result.Length}\r\nConnection: close\r\n\r\n"));
    await stream.WriteAsync(result);
    client.Dispose();
    return;
  }
  var forwardPath = Path.ChangeExtension(Environment.ProcessPath!, ".forward-url");
  var backendForwardPath = Path.ChangeExtension(Environment.ProcessPath!, $".forward-{library}.url");
  if (File.Exists(backendForwardPath)) forwardPath = backendForwardPath;
  if (File.Exists(forwardPath) && requestPath is not "/api/version" and not "/test/environment")
  {
    var body = new char[contentLength];
    if (chunked)
    {
      var chunks = new StringBuilder();
      while (await reader.ReadLineAsync() is { } chunkHeader)
      {
        var size = int.Parse(chunkHeader.Split(';')[0], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
        if (size == 0) { await reader.ReadLineAsync(); break; }
        var chunk = new char[size];
        await reader.ReadBlockAsync(chunk.AsMemory());
        chunks.Append(chunk);
        await reader.ReadLineAsync();
      }
      body = chunks.ToString().ToCharArray();
      contentLength = body.Length;
    }
    else if (contentLength > 0) await reader.ReadBlockAsync(body.AsMemory());
    if (seppiaServe && requestPath == "/v1/chat/completions"
      && new string(body) is var seppiaRequest
      && seppiaRequest.Contains("SEPPIA_LONG_PREFILL_FIXTURE", StringComparison.Ordinal)
      && !seppiaRequest.Contains("SEPPIA_STEERING_REPLY_FIXTURE", StringComparison.Ordinal))
    {
      var marker = Path.Combine(AppContext.BaseDirectory, "seppia-prefill.pid");
      await File.WriteAllTextAsync(marker + ".tmp", Environment.ProcessId.ToString());
      File.Move(marker + ".tmp", marker, overwrite: true);
      // Simulates an engine that ignores a disconnected HTTP client during prefill.
      await Task.Delay(Timeout.InfiniteTimeSpan);
      return;
    }
    var progressFixture = requestPath == "/api/chat"
      && new string(body).Contains("inference progress fixture", StringComparison.Ordinal);
    if (progressFixture)
    {
      Console.Error.WriteLine("load_tensors: loading model tensors, this can take a while... (load_mode = mmap)");
      await Task.Delay(1000);
      Console.Error.WriteLine("slot update_slots: id 0 | task 1 | new prompt, n_ctx_slot = 131072");
      Console.Error.WriteLine("slot print_timing: id 0 | task 1 | prompt processing, n_tokens = 512, progress = 0.25, t = 1.00 s");
      await Task.Delay(1000);
      Console.Error.WriteLine("slot print_timing: id 0 | task 1 | prompt processing, n_tokens = 1536, progress = 0.75, t = 2.00 s");
      await Task.Delay(1000);
    }
    using var proxy = new HttpClient();
    using var forwarded = new HttpRequestMessage(
      new HttpMethod(requestLine.Split(' ')[0]),
      new Uri(new Uri((await File.ReadAllTextAsync(forwardPath)).Trim()), requestPath)
    );
    if (contentLength > 0) forwarded.Content = new StringContent(new string(body), Encoding.UTF8, "application/json");
    using var response = await proxy.SendAsync(forwarded);
    var forwardedBytes = await response.Content.ReadAsByteArrayAsync();
    if (progressFixture && response.IsSuccessStatusCode)
    {
      var frames = Encoding.UTF8.GetString(forwardedBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
      foreach (var frame in frames)
        if (frame["done"]?.GetValue<bool>() == true) frame["load_duration"] = 1_000_000_000L;
      forwardedBytes = Encoding.UTF8.GetBytes(string.Join('\n', frames.Select(frame => frame.ToJsonString())) + "\n");
    }
    await stream.WriteAsync(Encoding.ASCII.GetBytes(
      $"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase}\r\n"
      + $"Content-Type: {response.Content.Headers.ContentType}\r\n"
      + $"Content-Length: {forwardedBytes.Length}\r\nConnection: close\r\n\r\n"
    ));
    await stream.WriteAsync(forwardedBytes);
    client.Dispose();
    return;
  }
  var payload = requestPath switch
  {
    "/api/version" => JsonSerializer.Serialize(new { version = "fake-managed-1.0" }),
    "/api/tags" => JsonSerializer.Serialize(new
    {
      models = new[]
      {
        new
        {
          name = "managed:latest",
          size = 1_000_000_000L,
          digest = "managed-digest"
        }
      }
    }),
    "/api/ps" => JsonSerializer.Serialize(new { models = Array.Empty<object>() }),
    "/test/environment" => JsonSerializer.Serialize(new
    {
      processId = Environment.ProcessId,
      host,
      library = Environment.GetEnvironmentVariable("OLLAMA_LLM_LIBRARY"),
      cudaVisibleDevices = Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES"),
      hipVisibleDevices = Environment.GetEnvironmentVariable("HIP_VISIBLE_DEVICES"),
      rocrVisibleDevices = Environment.GetEnvironmentVariable("ROCR_VISIBLE_DEVICES"),
      vulkanVisibleDevices = Environment.GetEnvironmentVariable(
        "GGML_VK_VISIBLE_DEVICES"
      ),
      vulkan = Environment.GetEnvironmentVariable("OLLAMA_VULKAN"),
      spread = Environment.GetEnvironmentVariable("OLLAMA_SCHED_SPREAD"),
      contextLength = Environment.GetEnvironmentVariable("OLLAMA_CONTEXT_LENGTH"),
      kvCacheType = Environment.GetEnvironmentVariable("OLLAMA_KV_CACHE_TYPE"),
      flashAttention = Environment.GetEnvironmentVariable("OLLAMA_FLASH_ATTENTION"),
      noCloud = Environment.GetEnvironmentVariable("OLLAMA_NO_CLOUD")
    }),
    _ => JsonSerializer.Serialize(new { error = "not found" })
  };
  var status = requestPath is
    "/api/version" or "/api/tags" or "/api/ps" or "/test/environment"
      ? 200
      : 404;
  var bytes = Encoding.UTF8.GetBytes(payload);
  var headers = Encoding.ASCII.GetBytes(
    $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\n"
      + "Content-Type: application/json\r\n"
      + $"Content-Length: {bytes.Length}\r\n"
      + "Connection: close\r\n\r\n"
  );
  await stream.WriteAsync(headers);
  await stream.WriteAsync(bytes);
  client.Dispose();
}
