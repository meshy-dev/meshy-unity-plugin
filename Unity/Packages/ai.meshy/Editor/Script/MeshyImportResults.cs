using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

[assembly: InternalsVisibleTo("MeshyTests")]

/// <summary>
/// Outcome of recent /import requests, polled through GET /import_result.
/// Shared by the HTTP threads and the main thread, and kept when Unity reloads its scripts.
/// </summary>
internal static class MeshyImportResults
{
	const int MaxResults = 32;
	static readonly TimeSpan FinishedLifetime = TimeSpan.FromMinutes(10);
	// Only for an import that never got to finish
	static readonly TimeSpan UnfinishedLifetime = TimeSpan.FromMinutes(30);
	const string SessionKey = "ai.meshy.importResults";

	[Serializable]
	class Entry
	{
		public string id;
		public string json;
		public bool finished;
		public long ticks;
	}

	[Serializable]
	class SavedEntries
	{
		public List<Entry> entries = new();
	}

	[Serializable]
	class StateData
	{
		public string status;
	}

	[Serializable]
	class ErrorData : StateData
	{
		public string message;
	}

	[Serializable]
	class ImportedData : StateData
	{
		public string[] imported_animations;
		public int imported_animation_count;
	}

	[Serializable]
	class RequestData
	{
		public string[] animation_names;
	}

	// JsonUtility cannot leave a field out, so the optional count has its own type
	[Serializable]
	class ImportedDataWithExpected : ImportedData
	{
		public int expected_animation_count;
	}

	static readonly object _lock = new();
	static List<Entry> _entries = new();

	// Replaced by the tests
	internal static Func<DateTime> Now = () => DateTime.UtcNow;

	[InitializeOnLoadMethod]
	static void KeepAcrossScriptReload()
	{
		Restore();
		AssemblyReloadEvents.beforeAssemblyReload += Save;
	}

	/// <summary>Call before replying to /import, so a client polling right away finds the id.</summary>
	public static string Create()
	{
		string id = Guid.NewGuid().ToString("N");
		lock (_lock)
		{
			_entries.Add(new() { id = id, json = JsonUtility.ToJson(new StateData { status = "queued" }), ticks = Now().Ticks });
			Prune();
		}
		return id;
	}

	public static void SetImporting(string id) => Set(id, new StateData { status = "importing" }, false);

	/// <summary>The message goes to the web page: no URL, local path or animation name.</summary>
	public static void SetError(string id, string message) => Set(id, new ErrorData { status = "error", message = message }, true);

	/// <summary>With a requested list, the count is how many of those animations arrived; others are only named.</summary>
	public static void SetImported(string id, string[] animations, string[] requested)
	{
		if (requested == null)
		{
			Set(id, new ImportedData { status = "ok", imported_animations = animations, imported_animation_count = animations.Length }, true);
			return;
		}
		List<string> missing = requested.ToList();
		foreach (string name in animations) missing.Remove(name);
		Set(id, new ImportedDataWithExpected
		{
			status = "ok",
			imported_animations = animations,
			imported_animation_count = requested.Length - missing.Count,
			expected_animation_count = requested.Length
		}, true);
	}

	/// <summary>The JSON reply for an import, or null when it is unknown or forgotten.</summary>
	public static string Get(string id)
	{
		lock (_lock)
		{
			Prune();
			return _entries.Find(e => e.id == id)?.json;
		}
	}

	/// <summary>The id parameter of a request path, or null when it is missing or not [A-Za-z0-9_-]{1,64}.</summary>
	public static string IdFromPath(string path)
	{
		Match match = Regex.Match(path, @"\?(?:[^&]*&)*?id=([^&]*)");
		return match.Success && Regex.IsMatch(match.Groups[1].Value, @"\A[A-Za-z0-9_-]{1,64}\z") ? match.Groups[1].Value : null;
	}

	/// <summary>
	/// The animation_names of an /import body, or null when it was not sent or is not a list of strings.
	/// JsonUtility cannot tell a missing list from an empty one, and an empty one means a rig without animations.
	/// </summary>
	public static string[] RequestedAnimations(string json)
	{
		const string text = @"""(?:[^""\\]|\\.)*""";
		return Regex.IsMatch(json, $@"(?<!\\)""animation_names""\s*:\s*\[\s*(?:{text}\s*(?:,\s*{text}\s*)*)?\]")
			? JsonUtility.FromJson<RequestData>(json).animation_names
			: null;
	}

	static void Set(string id, StateData data, bool finished)
	{
		string json = JsonUtility.ToJson(data);
		lock (_lock)
		{
			Entry entry = _entries.Find(e => e.id == id);
			if (entry == null) return;
			entry.json = json;
			entry.finished = finished;
			entry.ticks = Now().Ticks;
		}
	}

	static void Prune()
	{
		long now = Now().Ticks;
		_entries.RemoveAll(e => now - e.ticks > (e.finished ? FinishedLifetime : UnfinishedLifetime).Ticks);
		// The oldest finished result goes first; running imports stay as long as possible
		while (_entries.Count > MaxResults)
			_entries.Remove(_entries.OrderBy(e => !e.finished).ThenBy(e => e.ticks).First());
	}

	internal static void Save()
	{
		lock (_lock)
			SessionState.SetString(SessionKey, JsonUtility.ToJson(new SavedEntries { entries = _entries }));
	}

	internal static void Restore()
	{
		SavedEntries saved = JsonUtility.FromJson<SavedEntries>(SessionState.GetString(SessionKey, "{}")) ?? new();
		lock (_lock)
			_entries = saved.entries;

		// The queue and the pending scene placements do not survive a script reload
		foreach (string id in saved.entries.Where(e => !e.finished).Select(e => e.id).ToArray())
			SetError(id, "Unity reloaded its scripts before the import finished; check the project, then send the model again");
	}
}
