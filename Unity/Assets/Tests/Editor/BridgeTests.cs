using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

/// <summary>Sends models to the running bridge over HTTP. Port 5326 must be free.</summary>
public class BridgeTests
{
	const string Bridge = "http://127.0.0.1:5326";
	// root > hips, one skinned triangle, animations "walk" and "run"
	const string Fbx = "Assets/Tests/Editor/two_animations.fbx.bytes";
	static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

	MeshyBridgeWindow window;
	string name;

	[SetUp]
	public void Open()
	{
		name = "BridgeTest" + Guid.NewGuid().ToString("N").Substring(0, 6);
		window = ScriptableObject.CreateInstance<MeshyBridgeWindow>();
	}

	[TearDown]
	public void Close()
	{
		UnityEngine.Object.DestroyImmediate(window);
		foreach (GameObject placed in Placed()) UnityEngine.Object.DestroyImmediate(placed);
		foreach (string folder in AssetDatabase.GetSubFolders("Assets/MeshyImports").Where(f => f.Contains(name)))
			AssetDatabase.DeleteAsset(folder);
	}

	GameObject[] Placed() => SceneManager.GetActiveScene().GetRootGameObjects()
		.Where(o => PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(o).Contains(name)).ToArray();

	static byte[] Zip(params (string name, byte[] data)[] files)
	{
		using MemoryStream stream = new();
		using (ZipArchive zip = new(stream, ZipArchiveMode.Create))
			foreach ((string fileName, byte[] data) in files)
				using (Stream entry = zip.CreateEntry(fileName).Open())
					entry.Write(data, 0, data.Length);
		return stream.ToArray();
	}

	// Serves one file once, on its own port
	static string Serve(byte[] data)
	{
		TcpListener listener = new(IPAddress.Loopback, 0);
		listener.Start();
		Task.Run(() =>
		{
			using TcpClient client = listener.AcceptTcpClient();
			using NetworkStream stream = client.GetStream();
			stream.Read(new byte[8192], 0, 8192);
			byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n");
			stream.Write(head, 0, head.Length);
			stream.Write(data, 0, data.Length);
			listener.Stop();
		});
		return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/model";
	}

	static async Task<(int status, string body)> Send(string method, string path, string body = null, string origin = null)
	{
		using HttpRequestMessage request = new(new HttpMethod(method), Bridge + path);
		if (body != null) request.Content = new StringContent(body);
		if (origin != null) request.Headers.Add("Origin", origin);
		using HttpResponseMessage response = await Http.SendAsync(request).ConfigureAwait(false);
		return ((int)response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
	}

	static IEnumerator Wait(Task task)
	{
		while (!task.IsCompleted) yield return null;
		if (task.Exception != null) throw task.Exception;
	}

	static IEnumerator WaitForServer()
	{
		while (!MeshyBridgeWindow.IsRunning) yield return null;
	}

	string result;

	// extraFields: raw JSON added to the request
	IEnumerator Import(byte[] file, string extraFields = "")
	{
		yield return WaitForServer();
		string body = $"{{\"url\":\"{Serve(file)}\",\"format\":\"fbx\",\"name\":\"{name}\",\"frameRate\":30{extraFields}}}";
		Task<(int status, string body)> import = Task.Run(() => Send("POST", "/import", body, "https://www.meshy.ai"));
		yield return Wait(import);
		Assert.AreEqual(200, import.Result.status, import.Result.body);
		string id = Regex.Match(import.Result.body, "\"import_id\":\"([0-9a-f]{32})\"").Groups[1].Value;

		double deadline = EditorApplication.timeSinceStartup + 60;
		do
		{
			Assert.Less(EditorApplication.timeSinceStartup, deadline, "no result");
			Task<(int status, string body)> poll = Task.Run(() => Send("GET", "/import_result?id=" + id));
			yield return Wait(poll);
			Assert.AreEqual(200, poll.Result.status);
			result = poll.Result.body;
		} while (Regex.IsMatch(result, "queued|importing"));
	}

	[UnityTest]
	public IEnumerator ReportsEveryAnimation()
	{
		yield return Import(File.ReadAllBytes(Fbx), ",\"skeletal\":true,\"animation_names\":[\"walk\",\"run\",\"jump\"]");
		StringAssert.StartsWith("{\"status\":\"ok\"", result);
		StringAssert.Contains("\"walk\"", result);
		StringAssert.Contains("\"run\"", result);
		StringAssert.Contains("\"imported_animation_count\":2,\"expected_animation_count\":3", result);
		Assert.AreEqual(1, Placed().Length);
	}

	[UnityTest]
	public IEnumerator OldRequestKeepsAnimations()
	{
		yield return Import(File.ReadAllBytes(Fbx));
		StringAssert.Contains("\"imported_animation_count\":2", result);
		StringAssert.DoesNotContain("expected", result);
	}

	[UnityTest]
	public IEnumerator RigOnlyHasNoClip()
	{
		yield return Import(File.ReadAllBytes(Fbx), ",\"animation_names\":[]");
		StringAssert.Contains("\"imported_animations\":[],\"imported_animation_count\":0,\"expected_animation_count\":0", result);
		string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(Placed().Single());
		Assert.IsEmpty(AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>());
		Assert.IsNotNull(Placed().Single().GetComponentInChildren<SkinnedMeshRenderer>());
	}

	[UnityTest]
	public IEnumerator DrawsOnlyWhenSomethingChanged()
	{
		if (Application.isBatchMode || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
			Assert.Ignore("Needs a window on screen. Run this test in an open editor.");
		window.Show();
		try
		{
			int draws = 0;
			bool drawnRunning = false;
			window.rootVisualElement.panel.visualTree.Q<IMGUIContainer>().onGUIHandler += () =>
			{
				if (Event.current.type != EventType.Repaint) return;
				draws++;
				drawnRunning = MeshyBridgeWindow.IsRunning;
			};
			window.Repaint();
			for (int i = 0; i < 60; i++) yield return null;

			draws = 0;
			for (int i = 0; i < 60; i++) yield return null;
			Assert.That(draws, Is.LessThan(5));

			Assert.IsTrue(drawnRunning);
			MeshyBridgeWindow.StopServer();
			double deadline = EditorApplication.timeSinceStartup + 10;
			while (drawnRunning && EditorApplication.timeSinceStartup < deadline) yield return null;
			Assert.IsFalse(drawnRunning, "still shows the bridge as running");
		}
		finally
		{
			window.Close();
		}
	}

	[UnityTest]
	public IEnumerator ZipImportsEveryModel()
	{
		byte[] fbx = File.ReadAllBytes(Fbx);
		yield return Import(Zip(("a.fbx", fbx), ("b.fbx", fbx)));
		StringAssert.Contains("\"imported_animation_count\":4", result);
		GameObject[] models = Placed();
		Assert.AreEqual(2, models.Length);

		// Made within one second, and still each model has its own folder with its own materials
		string[] folders = models.Select(m => Path.GetDirectoryName(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(m))).ToArray();
		CollectionAssert.AllItemsAreUnique(folders);
		for (int i = 0; i < models.Length; i++)
			foreach (Material material in models[i].GetComponentInChildren<Renderer>().sharedMaterials)
				Assert.AreEqual(folders[i], Path.GetDirectoryName(AssetDatabase.GetAssetPath(material)));
	}

	[UnityTest]
	public IEnumerator BrokenFilesAreErrors()
	{
		LogAssert.ignoreFailingMessages = true; // the bridge and Unity both log these files
		byte[] broken = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0broken");
		byte[] fbx = File.ReadAllBytes(Fbx);
		foreach (byte[] file in new[] { broken, Zip(("readme.txt", broken)), Zip(("a.fbx", fbx), ("secret_move.fbx", broken)), new byte[] { (byte)'P', (byte)'K', 3, 4, 0 } })
		{
			yield return Import(file);
			StringAssert.StartsWith("{\"status\":\"error\",\"message\":\"", result);
			StringAssert.DoesNotContain("secret_move", result);
		}
	}

	[UnityTest]
	public IEnumerator LogHoldsNoRequestContent()
	{
		StringBuilder log = new();
		Application.LogCallback collect = (message, stack, _) => { lock (log) log.AppendLine(message).AppendLine(stack); };
		Application.logMessageReceivedThreaded += collect;
		yield return Import(Zip(("secret_move.fbx", File.ReadAllBytes(Fbx))), ",\"animation_names\":[\"walk\",\"secret_wish\"]");
		Application.logMessageReceivedThreaded -= collect;
		string bridge = string.Join("\n", log.ToString().Split('\n').Where(line => line.Contains("[Meshy Bridge]")));
		StringAssert.Contains("Downloading", bridge);
		foreach (string hidden in new[] { "secret", "walk", "/model" })
			StringAssert.DoesNotContain(hidden, bridge);
	}

	[UnityTest]
	public IEnumerator AnswersAreChecked()
	{
		yield return WaitForServer();
		(string method, string path, string origin, int status, string body)[] cases =
		{
			("GET", "/status", null, 200, "\"plugin_version\":\"" + JsonUtility.FromJson<Package>(File.ReadAllText("Packages/ai.meshy/package.json")).version + "\""),
			("GET", "/status", null, 200, "\"version\":\"" + Application.unityVersion + "\""),
			("GET", "/status?t=1", "https://www.meshy.ai", 200, "\"dcc\":\"unity\""),
			("GET", "/import_result", null, 400, "missing or invalid id"),
			("GET", "/import_result?id=a%20b", null, 400, "missing or invalid id"),
			("GET", "/import_result?id=unknown", "https://www.meshy.ai", 404, "import not found"),
			("GET", "/import_result?id=unknown", "https://example.com", 403, "origin not allowed"),
			("GET", "/import_results", null, 404, "path not found"),
			("OPTIONS", "/import_result?id=unknown", "https://www.meshy.ai", 200, ""),
		};
		foreach (var c in cases)
		{
			Task<(int status, string body)> reply = Task.Run(() => Send(c.method, c.path, null, c.origin));
			yield return Wait(reply);
			Assert.AreEqual(c.status, reply.Result.status, c.path);
			StringAssert.Contains(c.body, reply.Result.body);
		}
	}

	[UnityTest]
	public IEnumerator OnlyThisComputerCanConnect()
	{
		yield return WaitForServer();
		Task<string> local = Task.Run(() => Http.GetStringAsync("http://localhost:5326/status"));
		yield return Wait(local);
		StringAssert.Contains("\"dcc\":\"unity\"", local.Result);

		IPAddress[] others = NetworkInterface.GetAllNetworkInterfaces()
			.Where(n => n.OperationalStatus == OperationalStatus.Up)
			.SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
			.Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).ToArray();
		if (others.Length == 0) Assert.Ignore("This computer has no network address.");
		foreach (IPAddress address in others)
		{
			using TcpClient client = new();
			Task connect = client.ConnectAsync(address, 5326);
			double deadline = EditorApplication.timeSinceStartup + 5;
			while (!connect.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
			Assert.AreNotEqual(TaskStatus.RanToCompletion, connect.Status, "reachable from the network");
		}
	}

	[Serializable]
	class Package
	{
		public string version;
	}
}

public class ImportResultsTests
{
	DateTime now;

	[SetUp]
	public void StartEmpty()
	{
		Forget();
		now = DateTime.UtcNow;
		MeshyImportResults.Now = () => now;
	}

	[TearDown]
	public void Forget()
	{
		MeshyImportResults.Now = () => DateTime.UtcNow;
		SessionState.EraseString("ai.meshy.importResults");
		MeshyImportResults.Restore();
	}

	[TestCase("{}", null)]
	[TestCase("{\"animation_names\":null}", null)]
	[TestCase("{\"animation_names\":[1,2]}", null)]
	[TestCase("{\"animation_names\":\"walk\"}", null)]
	[TestCase("{\"name\":\"\\\"animation_names\\\":[]\"}", null)]
	[TestCase("{\"animation_names\":[]}", new string[0])]
	[TestCase("{ \"animation_names\" : [ \"a\" , \"b],\\\"\", \"走\\\\\" ] }", new[] { "a", "b],\"", "走\\" })]
	public void MissingAndEmptyListsDiffer(string json, string[] expected) =>
		Assert.AreEqual(expected, MeshyImportResults.RequestedAnimations(json));

	[Test]
	public void ForgetsOldResults()
	{
		string done = MeshyImportResults.Create(), stuck = MeshyImportResults.Create();
		MeshyImportResults.SetError(done, "x");
		now = now.AddMinutes(10);
		Assert.IsNotNull(MeshyImportResults.Get(done));
		now = now.AddSeconds(1);
		Assert.IsNull(MeshyImportResults.Get(done));
		now = now.AddMinutes(20).AddSeconds(-1);
		Assert.IsNotNull(MeshyImportResults.Get(stuck));
		now = now.AddSeconds(1);
		Assert.IsNull(MeshyImportResults.Get(stuck));
	}

	[Test]
	public void FinishedResultsGoFirst()
	{
		string running = MeshyImportResults.Create();
		string[] done = Enumerable.Range(0, 32).Select(_ =>
		{
			now = now.AddSeconds(1);
			string id = MeshyImportResults.Create();
			MeshyImportResults.SetError(id, "x");
			return id;
		}).ToArray();
		Assert.IsNotNull(MeshyImportResults.Get(running));
		Assert.IsNull(MeshyImportResults.Get(done[0]));
		Assert.IsNotNull(MeshyImportResults.Get(done[1]));
	}

	[TestCase(new[] { "walk", "rest" }, new[] { "walk" }, 1)]
	[TestCase(new[] { "walk", "run" }, new[] { "walk", "jump" }, 1)]
	[TestCase(new[] { "walk", "walk" }, new[] { "walk", "walk" }, 2)]
	[TestCase(new[] { "walk" }, new[] { "walk", "walk" }, 1)]
	public void OnlyRequestedAnimationsCount(string[] imported, string[] requested, int count)
	{
		string id = MeshyImportResults.Create();
		MeshyImportResults.SetImported(id, imported, requested);
		StringAssert.EndsWith($"[\"{string.Join("\",\"", imported)}\"],\"imported_animation_count\":{count},\"expected_animation_count\":{requested.Length}}}", MeshyImportResults.Get(id));
	}
}

// Unity runs [SetUp] again after a script reload, so this one has none
public class ScriptReloadTests
{
	[UnityTest]
	public IEnumerator SurvivesScriptReload()
	{
		string done = MeshyImportResults.Create(), queued = MeshyImportResults.Create();
		MeshyImportResults.SetImported(done, new[] { "walk" }, null);
		SessionState.SetString("BridgeTests.ids", done + " " + queued);
		EditorUtility.RequestScriptReload();
		yield return new WaitForDomainReload();
		string[] ids = SessionState.GetString("BridgeTests.ids", "").Split(' ');
		StringAssert.Contains("\"walk\"", MeshyImportResults.Get(ids[0]));
		StringAssert.Contains("Unity reloaded its scripts", MeshyImportResults.Get(ids[1]));
	}
}
