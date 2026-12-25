// Self-tests for edition selection and wake matching.

namespace MyDot;

// Edition identity and wake matching. Uses a synthetic root; no audio, no microphone, no network.
/// <summary>Self-tests for edition selection, edition files and edition wake matching.</summary>
internal static class EditionSelfTests
{
    public static void Run(string testRoot, List<string> tests)
    {
        var root = Path.Combine(testRoot, "edition-test");
        var saved = Edition.Current;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "engine", "claude"));
            Directory.CreateDirectory(Path.Combine(root, "data"));
            File.WriteAllText(Path.Combine(root, "engine", "claude", "edition.json"),
                "{\"edition\":\"claude\",\"engine\":\"claude\",\"assistantName\":\"Claude\",\"spokenName\":\"Claude\",\"wake\":{\"names\":[\"Claude\"],\"vocabularyPrompt\":\"Claude, what time is it?\"}," +
                "\"singleInstance\":{\"mutex\":\"Local\\\\myDot.Claude.Resident\",\"pipePrefix\":\"myDot.Claude.Show\"},\"startupRegistryValue\":\"myDot-Claude\",\"connectors\":false,\"maxWorkers\":2,\"startListeningPrivate\":true}");

            var legacy = EditionInfo.Legacy;
            if (legacy.Mutex != @"Local\myDot.Resident" || legacy.PipePrefix != "myDot.Show" || legacy.StartupRegistryValue != "myDot" || legacy.AssistantName != "Cortana" || legacy.StartListeningPrivate)
                throw new Exception("The default edition no longer carries the 0.15.7 identity.");
            if (Edition.SelectedId(root, [], _ => null) != "cortana") throw new Exception("No selection must mean the default edition.");
            File.WriteAllText(Path.Combine(root, "data", "edition.txt"), "claude\n");
            if (Edition.SelectedId(root, [], _ => null) != "claude") throw new Exception("data\\edition.txt was not honoured.");
            if (Edition.SelectedId(root, ["--edition", "cortana"], _ => null) != "cortana") throw new Exception("--edition must override the file.");

            var claude = Edition.Init(root, [], _ => null);
            if (claude.Mutex == legacy.Mutex || claude.PipePrefix == legacy.PipePrefix || claude.StartupRegistryValue == legacy.StartupRegistryValue)
                throw new Exception("The Claude edition shares single-instance or startup identity with Cortana.");
            if (claude.Connectors || claude.WakeNames.Length != 1 || claude.WakeNames[0] != "Claude" || !claude.StartListeningPrivate) throw new Exception("Claude edition values wrong.");
            if (WakeWord.Match("Hey Claude, what time is it?")?.Request != "what time is it?") throw new Exception("Claude wake name not matched.");
            if (WakeWord.Match("Cortana, what time is it?") != null || WakeWord.Match("Claudette said hello") != null) throw new Exception("Claude edition matched another name.");
            if (VoiceGreeting.Text != "Hi, I'm Claude. Would you like me to take notes?") throw new Exception("Claude greeting wrong.");

            try { Edition.Init(root, ["--edition", "nope"], _ => null); throw new Exception("An undeclared edition was accepted."); }
            catch (InvalidOperationException) { /* expected */ }

            typeof(Edition).GetField("current", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, null);
            if (!Edition.Current.IsDefault || WakeWord.Match("Cortana, what time is it?")?.Request != "what time is it?") throw new Exception("The default edition changed behaviour.");
            tests.Add("Editions: Cortana keeps the 0.15.7 identity; Claude has its own mutex, pipe, startup value, wake name and greeting; unknown editions are refused (synthetic root).");
        }
        finally
        {
            typeof(Edition).GetField("current", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, saved);
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
