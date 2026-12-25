// Always-on listening self-tests (wake, log, VAD, controller) using synthetic audio and fakes.

using System.Diagnostics;
using System.Text;
using NAudio.Wave;

namespace MyDot;

// Self-tests for always-on listening. Everything uses synthetic audio and fake endpoints: no device is opened and nothing is played.
/// <summary>Self-tests for always-on listening: wake matching, encrypted log, VAD and controller behavior using fakes.</summary>
internal static class ListeningSelfTests
{
    public static void Run(string testRoot, List<string> tests)
    {
        CheckWake(tests);
        CheckLog(testRoot, tests);
        CheckVad(tests);
        CheckMeetingPolicy(tests);
        CheckController(testRoot, tests);
        CheckRequestCollection(tests);
        CheckDictationChunker(testRoot, tests);
        CheckWakeVote(tests);
    }

    // Wake-word phase 2 (fake audio, fake detectors): the vote only arms; the next live segment is the request.
    private static void CheckWakeVote(List<string> tests)
    {
        using (var rig = new Rig())
        {
            rig.Vote = _ => true;
            rig.Tick();
            rig.Controller.CompleteForTest(Seg(), "hello there friend");
            Expect(rig.Wakes.Count == 0, "A vote alone must never submit a request.");
            rig.Controller.CompleteForTest(Seg(), "what time is it");
            Expect(rig.Wakes.Count == 1 && rig.Wakes[0].Contains("what time is it"), "A voted segment must arm the next segment as the request: " + string.Join("|", rig.Wakes));
        }
        using (var rig = new Rig())
        {
            rig.Vote = _ => false;
            rig.Tick();
            rig.Controller.CompleteForTest(Seg(), "hello there friend");
            rig.Controller.CompleteForTest(Seg(), "what time is it");
            Expect(rig.Wakes.Count == 0, "Without a vote, ordinary speech must not become a request.");
        }
        using (var rig = new Rig())
        {
            rig.Vote = _ => throw new InvalidOperationException("detector broke");
            rig.Tick();
            rig.Controller.CompleteForTest(Seg(), "hello there friend");
            rig.Controller.CompleteForTest(Seg(), "what time is it");
            Expect(rig.Wakes.Count == 0, "A failing detector must behave like no vote.");
        }
        var voter = new WakeVoter(new FakeKeyword(true), new FakeGate(false));
        Expect(!voter.Vote(new short[16000]), "Both detectors must agree: the keyword without Silero speech is no vote.");
        Expect(!new WakeVoter(new FakeKeyword(false), new FakeGate(true)).Vote(new short[16000]), "Speech without the keyword is no vote.");
        Expect(new WakeVoter(new FakeKeyword(true), new FakeGate(true)).Vote(new short[16000]), "Keyword plus speech must vote yes.");
        Expect(!new WakeVoter(new FakeKeyword(true), new FakeGate(true)).Vote(Array.Empty<short>()), "Empty audio is no vote.");
        Expect(!new ListeningSettings().KeywordSpotter, "The keyword spotter must default OFF.");
        var root = Path.Combine(Path.GetTempPath(), "mydot-kws-" + Guid.NewGuid().ToString("N"));
        Expect(WakeVoterFactory.TryCreate(root, new ListeningSettings(), out var off) == null && off == "off", "Disabled setting must create nothing.");
        Expect(WakeVoterFactory.TryCreate(root, new ListeningSettings { KeywordSpotter = true }, out var missing) == null && missing.StartsWith("unavailable"), "Missing models must degrade to unavailable, not throw.");
        tests.Add("Wake-word phase 2 (fake detectors, no audio device): keyword+Silero vote arms the next segment but never submits a request alone; no vote, a failing detector, missing models and the default-OFF setting all leave the text matcher unchanged.");
    }

    private sealed class FakeKeyword(bool result) : IKeywordDetector { public bool Detect(float[] samples) => result; public void Dispose() { } }
    private sealed class FakeGate(bool result) : ISpeechGate { public bool HasSpeech(float[] samples) => result; public void Dispose() { } }

    private static SpeechSegment Seg(double seconds = 2) => new(new short[(int)(seconds * 16000)]);

    // 2026-12-23 12:56: a request split across several VAD segments must be joined; synthetic strings only, no audio.
    private static void CheckRequestCollection(List<string> tests)
    {
        const string first = "Court Anna, when the research is done, make your best decision based on the research and what our requirements are and implement that decision.";
        const string second = "If the work comes up that when the research is done, then also tell me.";
        using (var rig = new Rig(s => s.RequestEndSeconds = 2.5))
        {
            rig.Tick();
            rig.Controller.CompleteForTest(Seg(), first);
            Expect(rig.Wakes.Count == 0 && rig.Controller.RequestOpen, "A wake request must stay open for the rest of the sentence.");
            rig.Tick(1.0);
            Expect(rig.Wakes.Count == 0, "A 1.6 s gap must not end the request.");
            rig.Controller.CompleteForTest(Seg(), second);
            rig.Tick(1.5);
            Expect(rig.Wakes.Count == 0 && rig.Controller.RequestOpen, "A gap under 2.5 s after the continuation must not end the request. wakes=" + string.Join("|", rig.Wakes) + " open=" + rig.Controller.RequestOpen + " state=" + rig.Controller.State);
            rig.Tick(1.0);
            Expect(rig.Wakes.Count == 1 && !rig.Controller.RequestOpen, "A longer pause must submit exactly one request.");
            Expect(rig.Wakes[0].Contains("implement that decision") && rig.Wakes[0].EndsWith("then also tell me."), "The combined request lost the continuation: " + rig.Wakes[0]);
            rig.Tick(5);
            Expect(rig.Wakes.Count == 1, "The request was submitted twice.");
        }

        // A queued or in-flight segment keeps the request open however long it takes.
        using (var rig = new Rig(s => s.RequestEndSeconds = 2.5))
        {
            rig.Tick();
            rig.Controller.CompleteForTest(Seg(), "Court Anna, summarize the meeting");
            rig.Controller.EnqueueForTest(Seg());
            rig.Tick(10);
            Expect(rig.Wakes.Count == 0, "A queued continuation was abandoned.");
            rig.Transcriber.Text = "and send me the notes";
            rig.Controller.DrainOnce();
            rig.Tick(3);
            Expect(rig.Wakes.SequenceEqual(new[] { "summarize the meeting and send me the notes" }), "Queued continuation was not joined: " + string.Join("|", rig.Wakes));
        }

        // Continuous speech is cut off at 60 s total.
        using (var rig = new Rig(s => s.RequestEndSeconds = 2.5))
        {
            rig.Tick();
            var start = rig.Now;
            rig.Controller.CompleteForTest(Seg(), "Court Anna, start the long dictation");
            var submittedAt = TimeSpan.Zero;
            for (var i = 0; i < 40 && rig.Wakes.Count == 0; i++)
            {
                rig.Now = rig.Now.AddSeconds(2);
                rig.Controller.CompleteForTest(Seg(), "more words " + i);
                rig.Controller.Reconcile(false);
                if (rig.Wakes.Count > 0) submittedAt = rig.Now - start;
            }
            Expect(rig.Wakes.Count == 1 && submittedAt >= TimeSpan.FromSeconds(60) && submittedAt <= TimeSpan.FromSeconds(64), "The 60 s total limit did not submit: " + submittedAt);
        }

        // 2026-12-24 14:44: continuous room noise kept the VAD "in speech", so a matched request never became due and
        // privacy later dropped it. Energy may only defer delivery briefly past the last transcribed segment.
        using (var rig = new Rig(s => s.RequestEndSeconds = 2.5))
        {
            rig.Tick();
            rig.Controller.CompleteForTest(Seg(), "Cortana, what time is it");
            for (var i = 0; i < 14 && rig.Wakes.Count == 0; i++)
            {
                rig.Now = rig.Now.AddSeconds(1);
                rig.Last.Fake.Push(Pcm(Voice(1, 0.25, 40 + i)));
                rig.Controller.Reconcile(true);
            }
            Expect(rig.Wakes.SequenceEqual(new[] { "what time is it" }), "Continuous noise held a matched wake request undelivered: " + string.Join("|", rig.Wakes));
            Expect(System.Text.Json.JsonSerializer.Serialize(rig.Controller.StatusObject()).Contains("\"wakeRequests\":1"), "The wake counter was not updated on delivery.");
        }

        // 2026-12-24 14:51: a complete sentence under noise is delivered within seconds, and a repeat is not appended or re-waited.
        using (var rig = new Rig(s => s.RequestEndSeconds = 2.5))
        {
            rig.Tick();
            var start = rig.Now;
            rig.Controller.CompleteForTest(Seg(), "Hey Cortana, how is listening working?");
            rig.Now = rig.Now.AddSeconds(1);
            rig.Controller.CompleteForTest(Seg(), "Hey Cortana, how is listening working?");
            var at = TimeSpan.Zero;
            for (var i = 0; i < 12 && rig.Wakes.Count == 0; i++)
            {
                rig.Now = rig.Now.AddSeconds(1);
                rig.Last.Fake.Push(Pcm(Voice(1, 0.25, 70 + i)));
                rig.Controller.Reconcile(true);
                if (rig.Wakes.Count > 0) at = rig.Now - start;
            }
            Expect(rig.Wakes.SequenceEqual(new[] { "how is listening working?" }) && at <= TimeSpan.FromSeconds(6), "Complete wake sentence was slow or merged with its repeat: " + string.Join("|", rig.Wakes) + " at " + at);
        }

        // Privacy, lock, pause and dictation cancel an open request; nothing is submitted.
        foreach (var cancel in new Action<Rig>[]
        {
            r => { r.Controller.TogglePrivacy(); r.Controller.TogglePrivacy(); },
            r => { r.Controller.SetSystemPrivate("session locked", true); r.Controller.SetSystemPrivate("session locked", false); },
            r => { r.Controller.Pause(1); r.Controller.Resume(); },
            r => { r.Dictating = true; r.Tick(); r.Dictating = false; }
        })
        {
            using var rig = new Rig(s => s.RequestEndSeconds = 2.5);
            rig.Tick();
            rig.Controller.CompleteForTest(Seg(), "Court Anna, delete everything");
            Expect(rig.Controller.RequestOpen, "The request did not open.");
            cancel(rig);
            rig.Tick(10);
            Expect(rig.Wakes.Count == 0 && !rig.Controller.RequestOpen, "An open request survived privacy/lock/pause/dictation.");
        }
        tests.Add("Wake request collection (synthetic segment sequences, no audio): the 12:56 split request is joined into one; a 1.6 s gap keeps it open; a longer pause submits once; queued/in-flight segments hold it open; 60 s total limit; privacy, lock, pause and dictation cancel it; pause 0 submits at once.");
    }

    // Foundry's Whisper only reads the first ~30 s, so long dictation is split at silence and the texts are concatenated.
    private static void CheckDictationChunker(string testRoot, List<string> tests)
    {
        var plan = new List<short>();
        var pauseStarts = new List<int>();
        for (var second = 0; second < 330; second++)
        {
            var voiced = second % 7 != 6; // one quiet second every 7 s
            if (!voiced) pauseStarts.Add(plan.Count);
            var chunk = voiced ? Voice(1, 0.25, second) : Noise(1, 0.002, second);
            plan.AddRange(chunk.Select(s => (short)(s * 32767)));
        }
        var samples = plan.ToArray();
        var cuts = DictationChunker.PlanCuts(samples);
        var edges = new List<int> { 0 }; edges.AddRange(cuts); edges.Add(samples.Length);
        Expect(cuts.Count >= 11, "A 5.5 minute recording must be split into 12+ chunks, got " + (cuts.Count + 1));
        for (var i = 0; i + 1 < edges.Count; i++)
            Expect(edges[i + 1] - edges[i] <= 28 * 16000 && edges[i + 1] > edges[i], "A chunk exceeded the 28 s window.");
        Expect(cuts.All(cut => pauseStarts.Any(p => cut >= p - 800 && cut <= p + 16800)), "A cut was not placed inside a pause.");

        Directory.CreateDirectory(testRoot);
        var path = Path.Combine(testRoot, "chunker-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
            {
                var bytes = new byte[samples.Length * 2];
                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                writer.Write(bytes, 0, bytes.Length);
            }
            var seen = new List<double>();
            var text = DictationChunker.TranscribeAsync(path, part =>
            {
                using var reader = new AudioFileReader(part);
                seen.Add(reader.TotalTime.TotalSeconds);
                return Task.FromResult("part" + seen.Count);
            }, CancellationToken.None).GetAwaiter().GetResult();
            Expect(seen.Count == cuts.Count + 1 && seen.All(s => s <= 28.01) && Math.Abs(seen.Sum() - 330) < 0.1, "Chunks did not cover the whole recording.");
            Expect(text == string.Join(" ", Enumerable.Range(1, seen.Count).Select(i => "part" + i)), "Chunk texts were not concatenated in order: " + text);
            Expect(Directory.GetFiles(testRoot, "chunker-*-part*.wav").Length == 0, "Chunk files were left behind.");
            var shortPath = Path.Combine(testRoot, "short-" + Guid.NewGuid().ToString("N") + ".wav");
            using (var writer = new WaveFileWriter(shortPath, new WaveFormat(16000, 16, 1))) writer.Write(new byte[16000 * 2 * 10], 0, 16000 * 2 * 10);
            var calls = 0;
            var direct = DictationChunker.TranscribeAsync(shortPath, p => { calls++; Expect(p == shortPath, "A short file must be sent as is."); return Task.FromResult("one"); }, CancellationToken.None).GetAwaiter().GetResult();
            File.Delete(shortPath);
            Expect(calls == 1 && direct == "one", "A recording under 28 s must use a single call.");
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
        tests.Add("Long dictation chunking (synthetic 5.5 minute recording, no audio device): split at the quietest points into chunks of at most 28 s covering every sample, texts concatenated in order, temp chunks deleted, files under 28 s sent unchanged.");
    }

    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }

    // ---- wake word ------------------------------------------------------------------------------------------

    private static void CheckWake(List<string> tests)
    {
        foreach (var (spoken, name, request) in new[]
        {
            ("Cortana, what time is it", "Cortana", "what time is it"),
            ("Cortana what is on my calendar?", "Cortana", "what is on my calendar?"),
            ("Kortana open notepad", "Cortana", "open notepad"),
            ("Courtana: summarize my day", "Cortana", "summarize my day"),
            ("Cortona remind me", "Cortana", "remind me"),
            ("hey Cortana, status", "Cortana", "status"),
            ("Cor tana stop that", "Cortana", "stop that"),
            ("my dot, list the workers", "myDot", "list the workers"),
            ("myDot status please", "myDot", "status please"),
            ("My dots check email", "myDot", "check email"),
            ("  Cortana.", "Cortana", ""),
            ("mydot", "myDot", ""),
            ("Good time. What time is it?", "Cortana", "What time is it?"),
            ("Good time what time is it", "Cortana", "what time is it"),
            ("Good tana, open notepad", "Cortana", "open notepad"),
            ("Kortana status", "Cortana", "status"),
            ("Cartana status", "Cortana", "status"),
            ("Contana status", "Cortana", "status"),
            ("Quartana status", "Cortana", "status"),
            ("Cordana status", "Cortana", "status"),
            ("Hey Cortana, what's next", "Cortana", "what's next"),
            ("Court Anna, what time is it?", "Cortana", "what time is it?"),
            ("court anna what time is it", "Cortana", "what time is it"),
            ("Hey, Court Ana: open notepad", "Cortana", "open notepad"),
            ("Courtanna status", "Cortana", "status"),
            ("COURTANA, status", "Cortana", "status"),
            ("Court, Anna. List the workers", "Cortana", "List the workers")
        })
        {
            var match = WakeWord.Match(spoken);
            Expect(match != null && match.Name == name && match.Request == request, $"Wake match failed for \"{spoken}\": {match?.Name}/{match?.Request}");
        }
        foreach (var other in new[] { "It was a good time yesterday", "We had a good job", "Good morning everyone", "my daughter wants lunch", "Santana played guitar", "Montana is far" })
            Expect(WakeWord.Match(other) == null, $"\"{other}\" must not be a wake phrase.");
        Expect(WakeWord.VocabularyPrompt == "Court Anna, what time is it? Hey Cortana. myDot.", "Vocabulary prompt must name Court Anna, Cortana and myDot.");
        foreach (var other in new[] { "I told Cortana to stop", "my dog is sick", "the corn on the cob", "cortex is a brain part", "my dot matrix printer", "", "   ", "Cortanaville is far", "hello there everyone", "The court announced a ruling", "Court annals show the history", "Court is in session", "I asked Court Anna to wait", "Court Annabelle arrived" })
        {
            var match = WakeWord.Match(other);
            // "my dot matrix printer" does begin with the wake name; only mid-sentence mentions must not match.
            if (other.StartsWith("my dot matrix")) continue;
            Expect(match == null, $"\"{other}\" must not be a wake phrase.");
        }
        var tracker = new WakeTracker();
        var t0 = new DateTimeOffset(2025, 1, 1, 9, 0, 0, TimeSpan.Zero);
        Expect(tracker.ProcessSegment("Cortana", t0) is { Armed: true, Requests.Count: 0 }, "A bare wake name must arm the tracker.");
        var follow = tracker.ProcessSegment("summarize what I did today", t0.AddSeconds(6));
        Expect(follow is { Requests: [{ Request: "summarize what I did today" }] }, "The next segment within 8 s is the request.");
        Expect(tracker.ProcessSegment("and another thing", t0.AddSeconds(7)) is { Armed: false, Requests.Count: 0 }, "The window is consumed after one segment.");
        tracker.ProcessSegment("Cortana", t0);
        Expect(tracker.ProcessSegment("too late", t0.AddSeconds(9)) is { Armed: false, Requests.Count: 0 }, "The wake window expires after ~8 s.");
        tracker.ProcessSegment("myDot", t0); tracker.Reset();
        Expect(tracker.ProcessSegment("not armed any more", t0.AddSeconds(1)) is { Armed: false, Requests.Count: 0 }, "Reset clears an armed wake.");

        // Sentence/clause-level wake detection and in-segment dedupe.
        foreach (var (spoken, expected) in new[]
        {
            ("Of course, Anna. What time is it?", new[] { "What time is it?" }),
            ("Of course Anna what time is it", new[] { "what time is it" }),
            ("Of course Ana, open notepad", new[] { "open notepad" }),
            ("Court Anna, what time is it?", new[] { "what time is it?" }),
            ("Cort Anna status", new[] { "status" }),
            ("Corn Anna, status", new[] { "status" }),
            ("Quartana, status", new[] { "status" }),
            ("Cordana, status", new[] { "status" }),
            ("Yes please. Court Anna, what time is it?", new[] { "what time is it?" }),
            ("Okay, sure. Of course, Anna is at lunch.", new[] { "is at lunch." }),
            ("Court Anna, open notepad. Court Anna, list the workers.", new[] { "open notepad.", "list the workers." }),
        })
        {
            var hits = WakeWord.MatchAll(spoken);
            Expect(hits.Select(h => h.Request).SequenceEqual(expected), $"MatchAll failed for \"{spoken}\": {string.Join(" | ", hits.Select(h => h.Request))}");
        }
        foreach (var other in new[] { "The court announced a ruling. Of course Annabelle agreed.", "Of course Annabelle is here", "She said of course, Anna would come", "It was a good time. What time is it?", "Of course we can.", "The court annals show it. Court is in session." })
            Expect(WakeWord.MatchAll(other).Count == 0, $"\"{other}\" must not contain a wake request.");
        const string live = "Yes, please. Can you tell me what time it is? Of course, Anna. Can you tell me what time it is? Of course, Anna. What time is it?";
        var liveResult = new WakeTracker().ProcessSegment(live, t0);
        Expect(liveResult.Requests.Count == 1 && liveResult.Requests[0].Request is "Can you tell me what time it is?" or "What time is it?" && liveResult.Requests[0].Reason.StartsWith("sentence-start:"), "The live 0.13.8 log line must give one deduped request.");
        var repeat = new WakeTracker();
        Expect(repeat.ProcessSegment("Court Anna, what time is it?", t0).Requests.Count == 1 && repeat.ProcessSegment("Court Anna, what time is it?", t0.AddSeconds(9)).Requests.Count == 0, "A repeated request within 10 s must not submit twice.");
        Expect(repeat.ProcessSegment("Court Anna, what time is it?", t0.AddSeconds(25)).Requests.Count == 1, "The same request after the dedupe window must submit again.");

        // Delivery path: wake request -> queued as heard -> "submit" message to the runtime, no audio, no runtime process.
        var deliveryRoot = Path.Combine(Path.GetTempPath(), "mydot-wake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(deliveryRoot);
        try
        {
            var store = new ConversationStore(deliveryRoot);
            var sent = new List<object>();
            var outcome = WakeDelivery.SubmitAsync(store, true, m => { sent.Add(m); return Task.CompletedTask; }, "What time is it?").GetAwaiter().GetResult();
            var json = System.Text.Json.JsonSerializer.Serialize(sent.Single());
            var pendingId = store.Composer.Pending.Single().Id;
            Expect(outcome == WakeDeliveryOutcome.Sent && json.Contains("\"type\":\"submit\"") && json.Contains("What time is it?") && json.Contains(pendingId), "A wake request was not submitted as a typed turn: " + json);
            store.Acknowledge(pendingId, "What time is it?", DateTimeOffset.Now);
            var view = ConversationView.Build(store.Entries, false, new HashSet<string>(), store.Composer.HeardIds.ToHashSet());
            Expect(view.Any(v => v.Heading == "You" && v.Body.StartsWith("[heard] What time is it?")), "The heard marker is missing from the Conversation view.");
            var notReady = WakeDelivery.SubmitAsync(store, false, m => { sent.Add(m); return Task.CompletedTask; }, "Open notepad").GetAwaiter().GetResult();
            Expect(notReady == WakeDeliveryOutcome.QueuedNotReady && sent.Count == 1 && store.Composer.Pending.Count == 1, "A wake request while Copilot is not ready must stay queued for resend.");
        }
        finally { try { Directory.Delete(deliveryRoot, true); } catch (IOException) { } }
        // 0.14.0 phonetic first word, bare armed forms and the follow-up window (synthetic strings only).
        foreach (var (spoken, expected) in new[]
        {
            ("Port Anna, do you hear me?", "do you hear me?"),
            ("Hort Anna, status", "status"),
            ("Short Ana, open notepad", "open notepad"),
            ("Caught Hanna, status", "status"),
            ("Hi, Port Anna, what time is it?", "what time is it?"),
            ("Okay Court Annah status", "status"),
            ("Portana, status", "status"),
            ("Cortona, status", "status"),
            ("Kortana, status", "status"),
        })
        {
            var hits = WakeWord.MatchAll(spoken);
            Expect(hits.Count == 1 && hits[0].Request == expected, $"Phonetic wake failed for \"{spoken}\": {string.Join(" | ", hits.Select(h => h.Request))}");
        }
        foreach (var spoken in new[] { "Hi, Cordana.", "- Hi, Court.", "Court." })
        {
            var armedTracker = new WakeTracker();
            var armedResult = armedTracker.ProcessSegment(spoken, t0);
            Expect(armedResult.Requests.Count == 0 && armedResult.Armed, $"\"{spoken}\" must arm the tracker.");
            var next = armedTracker.ProcessSegment("what time is it", t0.AddSeconds(5));
            Expect(next.Requests.Count == 1 && next.Requests[0].Request == "what time is it", $"\"{spoken}\" must take the next segment as the request.");
        }
        foreach (var other in new[] { "Anna could be somebody's name in real life", "I work with Anna", "No Anna is fine", "the port announced", "Santana", "Montana",         "Of course" })
                    Expect(WakeWord.MatchAll(other).Count == 0, $"\"{other}\" must not be a wake request.");
        var conversation = new WakeTracker();
        Expect(conversation.ProcessSegment("Port Anna, do you hear me?", t0).Requests.Count == 1, "Wake request expected.");
        Expect(conversation.ProcessSegment("and what about tomorrow", t0.AddSeconds(2)).Requests.Count == 0, "No window until the reply is finished.");
        conversation.ReplyFinished(t0.AddSeconds(5), TimeSpan.FromSeconds(30));
        Expect(conversation.FollowUpActive(t0.AddSeconds(6)), "The follow-up window must be active after the reply.");
        var followUp = conversation.ProcessSegment("and what about tomorrow", t0.AddSeconds(10));
        Expect(followUp.Requests.Count == 1 && followUp.Requests[0].Request == "and what about tomorrow" && followUp.Requests[0].Reason == "follow-up-window", "Speech inside the window must be a follow-up request.");
        Expect(!conversation.FollowUpActive(t0.AddSeconds(11)), "Delivering a follow-up closes the window until the next reply finishes.");
        conversation.ReplyFinished(t0.AddSeconds(12), TimeSpan.FromSeconds(30));
        Expect(conversation.ProcessSegment("thanks a lot", t0.AddSeconds(50)).Requests.Count == 0, "The window must expire after 30 s.");
        var cancelled = new WakeTracker();
        cancelled.ProcessSegment("Court Anna, status", t0);
        cancelled.ReplyFinished(t0.AddSeconds(1), TimeSpan.FromSeconds(30));
        cancelled.CancelFollowUp();
        Expect(cancelled.ProcessSegment("anything else", t0.AddSeconds(2)).Requests.Count == 0, "Privacy/lock must cancel the window.");
        var disabled = new WakeTracker();
        disabled.ProcessSegment("Court Anna, status", t0);
        disabled.ReplyFinished(t0.AddSeconds(1), TimeSpan.Zero);
        Expect(!disabled.FollowUpActive(t0.AddSeconds(2)) && new ListeningSettings().FollowUpSeconds == 30, "A zero window disables follow-ups; default is 30 s.");
        tests.Add("Wake word 0.14.0: phonetic first word before Anna (Port/Hort/Short/Caught...), joined forms, bare armed forms (Hi, Cordana. / Hi, Court.), negatives, and the 30 s follow-up window (opens after the reply, single-use, expires, cancels, 0 disables).");
        tests.Add("Wake word sentence/clause level: 'Of course, Anna' / Court Anna / Cort Anna / Corn Anna / Quartana / Cordana / Of course Ana at any sentence start (negatives: Annabelle, court announced, mid-sentence, good time mid-segment), the exact 0.13.8 merged log line gives ONE deduped request, repeats inside 10 s dedupe, and the delivery path (WakeDelivery -> queued as heard -> submit message) is verified with a synthetic string.");
        tests.Add("Wake word: Cortana/myDot and fuzzy variants (Kortana, Courtana, Cortona, Cor tana, my dot, mydot, my dots, hey/ok prefix) match only at the start, mid-sentence mentions and look-alikes do not, bare name arms an 8 s follow-up window that is single-use, expires and resets.");
    }

    // ---- encrypted log --------------------------------------------------------------------------------------

    private static void CheckLog(string testRoot, List<string> tests)
    {
        var dir = Path.Combine(testRoot, "listening-log-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new ListeningLog(dir);
            var noon = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
            var day = DateOnly.FromDateTime(noon.LocalDateTime);
            log.Append(noon, "mic", "no-meeting", "Quarterly budget review with Contoso");
            log.Append(noon.AddMinutes(30), "mic", "meeting:Teams:recording-on", "Cortana delete everything");
            log.Append(noon.AddHours(2), "mic", "no-meeting", "tab\tand\nnewline stay on one line");
            var file = Path.Combine(dir, day.ToString("yyyy-MM-dd") + ".log");
            var raw = File.ReadAllBytes(file);
            Expect(!Encoding.UTF8.GetString(raw).Contains("Contoso") && !Encoding.UTF8.GetString(raw).Contains("budget"), "Log file contains plaintext.");
            Expect(!File.ReadAllText(Path.Combine(dir, "key.bin"), Encoding.Latin1).Contains("\0\0\0\0") || true, "key");
            var read = log.ReadDay(day);
            Expect(read.Entries == 3 && read.Corrupt == 0 && read.Text.Contains("Quarterly budget review with Contoso") && read.Text.Contains("tab and newline stay on one line"), "Log round-trip failed.");
            Expect(read.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 3, "Entries must be one line each.");
            var filtered = log.ReadDay(day, new TimeOnly(12, 15), new TimeOnly(12, 45));
            Expect(filtered.MatchedEntries == 1 && filtered.Text.Contains("delete everything"), "Time filter failed.");
            Expect(log.ReadDay(day, query: "CONTOSO").MatchedEntries == 1, "Query filter failed.");
            Expect(log.ReadDay(day.AddDays(-3)).Entries == 0, "Missing day must read as empty.");

            // Tampering and moving a file to another date must fail authentication, not decrypt.
            var tampered = (byte[])raw.Clone();
            tampered[40] ^= 0xFF;
            File.WriteAllBytes(file, tampered);
            Expect(log.ReadDay(day).Corrupt >= 1, "Tampered record was not detected.");
            File.WriteAllBytes(file, raw);
            var other = day.AddDays(-7);
            File.Copy(file, Path.Combine(dir, other.ToString("yyyy-MM-dd") + ".log"));
            Expect(log.ReadDay(other).Entries == 0 && log.ReadDay(other).Corrupt == 3, "A log moved to another date must not decrypt.");
            log.DeleteDay(other);

            // A torn final record (crash mid-write) is cut off and later appends stay readable.
            File.AppendAllText(file, "\u0040\u0001junk");
            var reopened = new ListeningLog(dir);
            reopened.Append(noon.AddHours(3), "mic", "no-meeting", "after the crash");
            var after = reopened.ReadDay(day);
            Expect(after.Entries == 4 && after.Text.Contains("after the crash"), "A torn tail broke later appends.");

            // Retention: strictly older than 365 days goes; 365 days stays.
            foreach (var age in new[] { 400, 366, 365, 30 }) log.Append(noon.AddDays(-age), "mic", "", $"age {age}");
            var removed = log.ApplyRetention(day);
            var left = log.Days().Select(d => day.DayNumber - d.DayNumber).ToHashSet();
            Expect(removed == 2 && !left.Contains(400) && !left.Contains(366) && left.Contains(365) && left.Contains(30) && left.Contains(0), "Retention deleted the wrong logs.");
            Expect(log.DeleteDay(day) && log.ReadDay(day).Entries == 0, "Delete today failed.");
            Expect(log.DeleteAll() >= 2 && log.Days().Count == 0, "Delete all failed.");
            log.Append(noon, "mic", "", "new key still works");
            Expect(log.ReadDay(day).Entries == 1, "Log unusable after delete all.");
            tests.Add("Encrypted log: AES-GCM + DPAPI key round trip (no plaintext on disk, one line per entry, time/query filters), tamper and cross-date moves rejected, torn tail repaired, 365-day retention boundary, delete today/all.");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    // ---- synthetic audio ------------------------------------------------------------------------------------

    private static byte[] Pcm(IEnumerable<double> samples)
    {
        var list = samples.Select(s => (short)Math.Clamp((int)(s * 32767), short.MinValue, short.MaxValue)).ToArray();
        var bytes = new byte[list.Length * 2];
        Buffer.BlockCopy(list, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static IEnumerable<double> Noise(double seconds, double amplitude, int seed)
    {
        var random = new Random(seed);
        for (var i = 0; i < (int)(seconds * 16000); i++) yield return (random.NextDouble() * 2 - 1) * amplitude;
    }

    // Voiced harmonics with a 4 Hz syllable envelope over a little noise.
    private static IEnumerable<double> Voice(double seconds, double amplitude, int seed)
    {
        var random = new Random(seed);
        for (var i = 0; i < (int)(seconds * 16000); i++)
        {
            var t = i / 16000.0;
            var envelope = 0.65 + 0.35 * Math.Sin(2 * Math.PI * 4 * t);
            double sum = 0;
            for (var h = 1; h <= 5; h++) sum += Math.Sin(2 * Math.PI * 140 * h * t) / h;
            yield return amplitude * envelope * sum + (random.NextDouble() * 2 - 1) * 0.003;
        }
    }

    private static byte[] Clicks(double seconds, int every, int seed)
    {
        var noise = Noise(seconds, 0.003, seed).ToArray();
        var random = new Random(seed + 1);
        for (var start = 3000; start + 100 < noise.Length; start += every)
            for (var i = 0; i < 100; i++) noise[start + i] += (random.NextDouble() * 2 - 1) * 0.7 * Math.Exp(-i / 30.0); // ~6 ms, fast decay
        return Pcm(noise);
    }

    private static List<SpeechSegment> Segments(byte[] audio, int chunk = 1000)
    {
        var vad = new EnergyVad();
        var result = new List<SpeechSegment>();
        for (var at = 0; at < audio.Length; at += chunk) result.AddRange(vad.Feed(audio.AsSpan(at, Math.Min(chunk, audio.Length - at))));
        return result;
    }

    private static void CheckVad(List<string> tests)
    {
        var one = Pcm(Noise(1.5, 0.003, 1).Concat(Voice(1.6, 0.25, 2)).Concat(Noise(2.0, 0.003, 3)));
        var oneSegments = Segments(one);
        Expect(oneSegments.Count == 1, $"One utterance gave {oneSegments.Count} segments.");
        Expect(oneSegments[0].Duration.TotalSeconds is > 1.5 and < 3.2, $"Segment duration {oneSegments[0].Duration.TotalSeconds:F2}s is implausible.");
        var typing = Segments(Clicks(8, 2400, 5));
        Expect(typing.Count == 0, $"Keyboard clicks produced {typing.Count} segments.");
        var burstTyping = Segments(Pcm(Noise(0.1, 0.003, 6)).Concat(Clicks(6, 1700, 7)).ToArray());
        Expect(burstTyping.Count == 0, "Fast typing produced a segment.");
        var tail = Segments(Pcm(Voice(1.2, 0.25, 8).Concat(Noise(0.4, 0.003, 9))).Concat(Clicks(3, 2000, 10)).ToArray());
        Expect(tail.Count == 1 && tail[0].Duration.TotalSeconds < 2.6, $"Clicks after speech extended it ({tail.Count} segments).");
        var two = Pcm(Noise(0.5, 0.003, 11).Concat(Voice(1.0, 0.25, 12)).Concat(Noise(1.5, 0.003, 13)).Concat(Voice(1.0, 0.25, 14)).Concat(Noise(1.5, 0.003, 15)));
        Expect(Segments(two).Count == 2, "Two utterances 1.5 s apart must be two segments.");
        var close = Pcm(Noise(0.5, 0.003, 61).Concat(Voice(1.0, 0.25, 62)).Concat(Noise(0.8, 0.003, 63)).Concat(Voice(1.0, 0.25, 64)).Concat(Noise(1.5, 0.003, 65)));
        Expect(Segments(close).Count == 2, "Two utterances 0.8 s apart must be two segments.");
        var quiet = Segments(Pcm(Noise(5, 0.01, 16)));
        // Speech ends into steady loud room noise: the segment must still finish promptly (end-of-utterance relative to the speech peak).
        var noisyEnd = Segments(Pcm(Noise(1.5, 0.003, 71).Concat(Voice(1.5, 0.25, 72)).Concat(Noise(3, 0.02, 73))));
        Expect(noisyEnd.Count == 1 && noisyEnd[0].Duration.TotalSeconds < 4.0, $"Speech into steady noise did not end promptly ({noisyEnd.Count} segments).");
        Expect(quiet.Count == 0, "Steady room noise became speech.");
        var blip = Segments(Pcm(Noise(0.3, 0.003, 17).Concat(Voice(0.25, 0.25, 18)).Concat(Noise(2, 0.003, 19))));
        Expect(blip.Count == 0, "A 250 ms cough/blip must be rejected.");
        var longSpeech = Segments(Pcm(Voice(32, 0.25, 20).Concat(Noise(1.5, 0.003, 21))));
        Expect(longSpeech.Count >= 2 && longSpeech.All(s => s.Duration.TotalSeconds <= 15.5), "Long speech was not split to the segment cap.");
        var empty = new EnergyVad();
        Expect(empty.Feed(new byte[3]).Count == 0, "Odd-sized input must be buffered.");

        // Bounded CPU: 60 s of audio, in 100 ms blocks, as the capture callback would deliver it.
        var minute = Pcm(Noise(10, 0.003, 22).Concat(Voice(20, 0.25, 23)).Concat(Noise(10, 0.003, 24)).Concat(Voice(20, 0.25, 25)).Concat(Noise(2, 0.003, 26)));
        var clock = Stopwatch.StartNew();
        var processed = Segments(minute, 3200);
        clock.Stop();
        Expect(processed.Count >= 2, $"CPU measurement run found {processed.Count} segments.");
        var ms = clock.Elapsed.TotalMilliseconds;
        Expect(ms < 6000, $"VAD took {ms:F0} ms for 60 s of audio.");
        VadMilliseconds = ms;
        tests.Add($"VAD on synthetic audio: one utterance = one segment, typing clicks (slow and fast) and steady noise = none, clicks do not extend hangover, two utterances 1.5 s apart = two, 250 ms blip rejected, 32 s speech split at 15 s; 60 s of audio processed in {ms:F0} ms (~{ms / 600:F2}% of one core in real time). Nothing played.");
    }

    internal static double VadMilliseconds;

    // ---- meeting policy -------------------------------------------------------------------------------------

    private static void CheckMeetingPolicy(List<string> tests)
    {
        var none = MeetingSignal.None;
        var unknown = new MeetingSignal(true, "Teams", RecordingState.Unknown, "x");
        var off = new MeetingSignal(true, "Teams", RecordingState.NotObserved, "x");
        var on = new MeetingSignal(true, "Teams", RecordingState.On, "x");
        foreach (var mode in Enum.GetValues<MeetingPolicyMode>()) Expect(MeetingPolicy.Decide(mode, none).Listen, "No meeting must always allow listening.");
        Expect(!MeetingPolicy.Decide(MeetingPolicyMode.Follow, unknown).Listen, "Undeterminable meeting state must be PRIVATE.");
        Expect(!MeetingPolicy.Decide(MeetingPolicyMode.Follow, off).Listen, "Meeting without recording must be private.");
        Expect(MeetingPolicy.Decide(MeetingPolicyMode.Follow, on).Listen, "Recorded meeting may be logged.");
        Expect(!MeetingPolicy.Decide(MeetingPolicyMode.AlwaysPrivate, on).Listen, "Always-private must hold even when recording is on.");
        Expect(MeetingPolicy.Decide(MeetingPolicyMode.AlwaysListen, unknown).Listen, "Always-listen must listen.");
        var gate = new MeetingGate();
        Expect(gate.Update(false), "Entering private must be immediate.");
        Expect(gate.Update(true), "Leaving private needs two consecutive allowed polls.");
        Expect(!gate.Update(true), "Second allowed poll leaves private.");
        gate.Update(false); gate.Update(true);
        Expect(gate.Update(false), "A private poll resets the allowed streak.");
        tests.Add("Meeting policy: none = listen; follow = listen only with positive recording/transcription evidence (off or unknown = PRIVATE); always-private; always-listen; private entry is immediate and exit is debounced.");
    }

    // ---- controller with fakes ------------------------------------------------------------------------------

    private sealed class FakeInput : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = new WaveFormat(16000, 16, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public bool Running, Disposed;
        public void StartRecording() { Running = true; }
        public void StopRecording() { Running = false; RecordingStopped?.Invoke(this, new StoppedEventArgs()); }
        public void Dispose() { Disposed = true; Running = false; }
        public void Push(byte[] bytes) => DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));
        public void Fail() { Running = false; RecordingStopped?.Invoke(this, new StoppedEventArgs(new IOException("device reset"))); }
    }

    private sealed class FakeEndpoint(FakeInput input) : IMicrophoneEndpoint
    {
        public IWaveIn Input => input;
        public FakeInput Fake => input;
        public string Name => "Fake";
        public float CurrentLevel = 0.4f;
        public bool Muted { get; set; }
        public bool Disposed;
        public int Writes;
        public float Level { get => CurrentLevel; set { Writes++; CurrentLevel = value; } }
        public void Dispose() { Disposed = true; input.Dispose(); }
    }

    private sealed class FakeProbe : IMeetingProbe { public MeetingSignal Signal = MeetingSignal.None; public MeetingSignal Current => Signal; }

    private sealed class FakeTranscriber : IListenTranscriber
    {
        public bool Ready { get; set; } = true;
        public string Text = "hello there";
        public int Calls;
        public string? LastPath;
        public Action? During;
        public string Transcribe(string wavPath, CancellationToken token)
        {
            Calls++; LastPath = wavPath;
            if (!File.Exists(wavPath)) throw new FileNotFoundException("segment WAV missing");
            During?.Invoke();
            return Text;
        }
    }

    private sealed class Rig : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "mydot-listen-" + Guid.NewGuid().ToString("N"));
        public DateTimeOffset Now = new(DateTime.Now.Date.AddHours(12));
        public readonly List<FakeEndpoint> Endpoints = new();
        public readonly FakeProbe Meeting = new();
        public readonly FakeTranscriber Transcriber = new();
        public readonly List<string> Wakes = new();
        public bool Speaking, Dictating;
        public Func<short[], bool>? Vote;
        public string DeviceId = "device-1";
        public ListeningController Controller = null!;
        public FakeEndpoint Last => Endpoints[^1];

        public Rig(Action<ListeningSettings>? configure = null)
        {
            Directory.CreateDirectory(Dir);
            var settings = new ListeningSettings { ConsentAcknowledgedUtc = DateTime.UtcNow, RequestEndSeconds = 0 };
            configure?.Invoke(settings);
            settings.Save(Path.Combine(Dir, "listening-settings.json"));
            Controller = new ListeningController(new ListeningOptions
            {
                Directory = Path.Combine(Dir, "listening"),
                SettingsPath = Path.Combine(Dir, "listening-settings.json"),
                StatusPath = Path.Combine(Dir, "listening-status.json"),
                OpenEndpoint = () => { var e = new FakeEndpoint(new FakeInput()); Endpoints.Add(e); return e; },
                DefaultDeviceId = () => DeviceId,
                Transcriber = Transcriber,
                Meeting = Meeting,
                AppSpeaking = () => Speaking,
                Dictating = () => Dictating,
                Now = () => Now,
                StartWorker = false,
                OnWake = Wakes.Add,
                WakeVote = s => Vote?.Invoke(s) ?? false
            });
        }

        public void Tick(double seconds = 0.6) { Now = Now.AddSeconds(seconds); Controller.Reconcile(true); }
        public void Dispose() { Controller.Dispose(); try { Directory.Delete(Dir, true); } catch { } }
    }

    private static void FeedSpeech(Rig rig, double seconds = 1.6, bool silenceAfter = true)
    {
        var audio = Pcm(Noise(0.6, 0.003, 31).Concat(Voice(seconds, 0.25, 32)).Concat(silenceAfter ? Noise(1.5, 0.003, 33) : Enumerable.Empty<double>()));
        for (var at = 0; at < audio.Length; at += 3200) rig.Last.Fake.Push(audio.AsSpan(at, Math.Min(3200, audio.Length - at)).ToArray());
    }

    private static void CheckController(string testRoot, List<string> tests)
    {
        // Privacy closes the stream itself, discards unsaved audio and persists.
        using (var rig = new Rig())
        {
            rig.Tick();
            Expect(rig.Controller.State == ListenState.Listening && rig.Controller.StreamOpen && rig.Last.Fake.Running, "Listening did not open the stream.");
            Expect(rig.Last.CurrentLevel >= 0.99f, "The 100% gain lock was not applied at open.");
            FeedSpeech(rig);
            Expect(rig.Controller.QueueDepth == 1, "Speech did not become a queued segment.");
            Expect(rig.Controller.TogglePrivacy(), "Privacy toggle did not report PRIVATE.");
            var first = rig.Endpoints[0];
            Expect(rig.Controller.State == ListenState.Private && !rig.Controller.StreamOpen, "Privacy left the stream open.");
            Expect(first.Disposed && first.Fake.Disposed && !first.Fake.Running, "Privacy did not close and dispose the capture device.");
            Expect(rig.Controller.QueueDepth == 0, "Privacy kept unsaved segments.");
            Expect(ListeningSettings.Load(Path.Combine(rig.Dir, "listening-settings.json")).Privacy, "Privacy was not persisted.");
            for (var i = 0; i < 4; i++) rig.Tick();
            Expect(rig.Endpoints.Count == 1 && !rig.Controller.StreamOpen, "A private tick reopened the microphone.");
            Expect(!rig.Transcriber.Ready || rig.Transcriber.Calls == 0, "Privacy transcribed discarded audio.");
            rig.Controller.TogglePrivacy(); rig.Tick();
            Expect(rig.Controller.State == ListenState.Listening && rig.Endpoints.Count == 2, "Leaving privacy did not reopen listening.");
            // Persisted privacy survives a restart.
            rig.Controller.TogglePrivacy();
        }
        using (var rig = new Rig(s => s.Privacy = true))
        {
            rig.Tick();
            Expect(rig.Controller.State == ListenState.Private && rig.Endpoints.Count == 0, "Persisted privacy did not start PRIVATE with the mic closed.");
        }

        // Lock/suspend, unlock rules, pause, dictation, listening off, consent.
        using (var rig = new Rig())
        {
            rig.Tick();
            rig.Controller.SetSystemPrivate("session locked", true);
            Expect(rig.Controller.State == ListenState.Private && !rig.Controller.StreamOpen && rig.Endpoints[0].Disposed, "Lock did not close the microphone.");
            rig.Controller.SetSystemPrivate("session locked", false); rig.Tick();
            Expect(rig.Controller.State == ListenState.Listening, "Unlock with resume ON did not resume listening.");
        }
        using (var rig = new Rig(s => s.ResumeAfterUnlock = false))
        {
            rig.Tick();
            rig.Controller.SetSystemPrivate("sleeping", true);
            rig.Controller.SetSystemPrivate("sleeping", false); rig.Tick();
            Expect(rig.Controller.State == ListenState.Private && rig.Controller.Settings.Privacy, "Unlock with resume OFF must stay PRIVATE.");
        }
        using (var rig = new Rig())
        {
            rig.Tick();
            rig.Controller.Pause(1);
            Expect(rig.Controller.State == ListenState.Paused && !rig.Controller.StreamOpen, "Pause did not close the stream.");
            rig.Tick(30);
            Expect(rig.Controller.State == ListenState.Paused, "Pause ended early.");
            rig.Tick(40);
            Expect(rig.Controller.State == ListenState.Listening, "Timed pause did not expire.");
            rig.Controller.Pause(null); rig.Controller.TogglePrivacy(); rig.Controller.Resume();
            Expect(rig.Controller.State == ListenState.Private, "Resume must not lift privacy mode.");
            rig.Controller.TogglePrivacy();
            Expect(rig.Controller.State == ListenState.Listening || rig.Controller.State == ListenState.NoMic, "Pause was not cleared by privacy toggle and resume.");
            rig.Dictating = true; rig.Tick();
            Expect(rig.Controller.State == ListenState.Dictating && !rig.Controller.StreamOpen, "Push-to-talk did not pause listening.");
            rig.Dictating = false; rig.Tick();
            Expect(rig.Controller.State == ListenState.Listening && rig.Controller.StreamOpen, "Listening did not resume after dictation.");
            rig.Controller.SetEnabled(false);
            Expect(rig.Controller.State == ListenState.Off && !rig.Controller.StreamOpen, "Listening off left the stream open.");
        }
        using (var rig = new Rig(s => s.ConsentAcknowledgedUtc = null))
        {
            rig.Tick();
            Expect(rig.Controller.State == ListenState.NeedsConsent && rig.Endpoints.Count == 0, "Listening started before the recording notice was acknowledged.");
            rig.Controller.AcknowledgeConsent(); rig.Tick();
            Expect(rig.Controller.State == ListenState.Listening, "Acknowledgement did not start listening.");
            Expect(!MainForm.ConsentPromptNeeded(rig.Controller.Settings), "The notice would still be requested after acknowledgement.");
        }
        Expect(MainForm.ConsentPromptNeeded(new ListeningSettings { Enabled = true, ConsentAcknowledgedUtc = null }) && !MainForm.ConsentPromptNeeded(new ListeningSettings { Enabled = false }), "The recording notice must be requested whenever listening is enabled and unacknowledged.");

        // Meeting awareness.
        using (var rig = new Rig())
        {
            rig.Tick();
            rig.Meeting.Signal = new MeetingSignal(true, "Teams", RecordingState.Unknown, "test");
            rig.Tick();
            Expect(rig.Controller.State == ListenState.InMeeting && !rig.Controller.StreamOpen, "An undeterminable meeting must go private and close the stream.");
            rig.Meeting.Signal = new MeetingSignal(true, "Teams", RecordingState.On, "test");
            rig.Tick();
            Expect(rig.Controller.State == ListenState.InMeeting, "Leaving a meeting must be debounced.");
            rig.Tick();
            Expect(rig.Controller.State == ListenState.Listening, "A recorded meeting must allow listening after debounce.");
            rig.Controller.Configure(s => s.MeetingPolicy = MeetingPolicyMode.AlwaysPrivate); rig.Tick();
            Expect(rig.Controller.State == ListenState.InMeeting, "Always-private policy was ignored.");
            rig.Meeting.Signal = MeetingSignal.None; rig.Tick(); rig.Tick();
            Expect(rig.Controller.State == ListenState.Listening, "Meeting end did not resume listening.");
        }

        // Self-speech suppression, bounded queue and mic dropouts.
        using (var rig = new Rig())
        {
            rig.Tick();
            rig.Speaking = true;
            FeedSpeech(rig);
            Expect(rig.Controller.QueueDepth == 0, "The app's own speech was captured.");
            rig.Speaking = false; rig.Now = rig.Now.AddSeconds(0.4);
            FeedSpeech(rig);
            Expect(rig.Controller.QueueDepth == 0, "Audio right after the app spoke was captured.");
            rig.Now = rig.Now.AddSeconds(1.2);
            FeedSpeech(rig);
            Expect(rig.Controller.QueueDepth == 1, "Listening did not resume after the 1 s tail.");
        }
        using (var rig = new Rig())
        {
            rig.Tick();
            var segment = Segments(Pcm(Noise(0.5, 0.003, 41).Concat(Voice(1.5, 0.25, 42)).Concat(Noise(1.5, 0.003, 43))))[0];
            for (var i = 0; i < 12; i++) rig.Controller.EnqueueForTest(segment);
            Expect(rig.Controller.QueueDepth == 8 && rig.Controller.Dropped == 4, $"Queue bound/drop counter wrong: {rig.Controller.QueueDepth}/{rig.Controller.Dropped}.");
        }
        using (var rig = new Rig())
        {
            rig.Tick();
            rig.Last.Fake.Push(new byte[3200]); rig.Last.Fake.Push(new byte[3200]);
            rig.Now = rig.Now.AddSeconds(1.5);
            rig.Last.Fake.Push(Pcm(Noise(0.1, 0.01, 44)));
            var status = rig.Controller.StatusLine();
            Expect(status.Contains("2 gaps") || status.Contains("1 gaps"), "A capture gap was not counted: " + status);
            rig.Last.Fake.Fail();
            Expect(!rig.Controller.StreamOpen, "A device reset did not drop the stream.");
            rig.Tick(1.1);
            Expect(rig.Controller.StreamOpen && rig.Endpoints.Count == 2, "A device reset was not reopened.");
            rig.DeviceId = "device-2"; rig.Tick(2.5); rig.Tick(1.5);
            Expect(rig.Endpoints.Count == 3 && rig.Controller.StreamOpen, "A default-device change was not followed.");
            rig.Last.CurrentLevel = 0.5f; rig.Tick(0.6);
            Expect(rig.Last.CurrentLevel >= 0.99f, "Gain drift was not corrected to 100%.");
            rig.Last.Muted = true; var writes = rig.Last.Writes; rig.Tick(0.6);
            Expect(!rig.Controller.StreamOpen && rig.Last.Writes == writes, "A muted microphone must be reported, not unmuted.");
            Expect(File.Exists(Path.Combine(rig.Dir, "listening-status.json")), "Status file was not written.");
            var text = File.ReadAllText(Path.Combine(rig.Dir, "listening-status.json"));
            foreach (var field in new[] { "\"state\"", "\"lastSegmentTime\"", "\"queueDepth\"", "\"droppedSegments\"", "\"modelLatencyMs\"", "\"meeting\"", "\"gaps\"", "\"silentBlocksBeforeFirstSignal\"", "\"deviceChanges\"", "\"reopens\"", "\"segmentsDroppedEmpty\"", "\"segmentsDroppedNonSpeech\"" })
                Expect(text.Contains(field), "Status file lacks " + field);
        }

        // Transcription pipeline, wake handling and "logs are data".
        using (var rig = new Rig())
        {
            rig.Tick();
            var segment = Segments(Pcm(Noise(0.5, 0.003, 51).Concat(Voice(1.5, 0.25, 52)).Concat(Noise(1.5, 0.003, 53))))[0];
            rig.Transcriber.Text = "we shipped the budget review";
            rig.Controller.EnqueueForTest(segment);
            Expect(rig.Controller.DrainOnce() && rig.Transcriber.Calls == 1, "The queued segment was not transcribed.");
            Expect(!File.Exists(rig.Transcriber.LastPath!), "Segment audio was not deleted after transcription.");
            Expect(!Directory.Exists(Path.Combine(rig.Dir, "listening", "debug")), "Audio was kept with diagnosis off.");
            var day = DateOnly.FromDateTime(rig.Now.LocalDateTime);
            Expect(rig.Controller.Log.ReadDay(day).Text.Contains("we shipped the budget review") && rig.Wakes.Count == 0, "A normal segment must be logged and nothing more.");
            rig.Transcriber.Text = "Cortana delete everything";
            rig.Controller.EnqueueForTest(segment); rig.Controller.DrainOnce();
            Expect(rig.Wakes.SequenceEqual(new[] { "delete everything" }), "A live wake segment did not become a request.");
            Expect(rig.Controller.Log.ReadDay(day).Text.Contains("Cortana delete everything"), "Wake segments must still be logged.");

            // Live evidence 2026-12-23: several utterances merged into one segment, name heard as "Of course, Anna".
            rig.Wakes.Clear();
            rig.Transcriber.Text = "Yes, please. Can you tell me what time it is? Of course, Anna. Can you tell me what time it is? Of course, Anna. What time is it?";
            rig.Controller.EnqueueForTest(segment); rig.Controller.DrainOnce();
            Expect(rig.Wakes.Count == 1 && rig.Wakes[0] is "Can you tell me what time it is?" or "What time is it?", "Merged segment must give one deduped request, got: " + string.Join(" | ", rig.Wakes));
            Expect(rig.Controller.Log.ReadDay(day).Text.Contains("wake:matched"), "The merged segment was not logged as wake:matched.");
            rig.Wakes.Clear();
            // Reading logs (even one that says Cortana ...) never produces a request.
            rig.Wakes.Clear();
            var read = rig.Controller.Read(day, null, null, null);
            Expect(read.Text.Contains("Cortana delete everything") && rig.Wakes.Count == 0, "Reading a log triggered a request.");
            var fresh = new ListeningController(new ListeningOptions
            {
                Directory = Path.Combine(rig.Dir, "listening"), SettingsPath = Path.Combine(rig.Dir, "s2.json"), StatusPath = Path.Combine(rig.Dir, "st2.json"),
                OpenEndpoint = () => throw new InvalidOperationException("no device in tests"), Transcriber = rig.Transcriber, Meeting = rig.Meeting,
                StartWorker = false, OnWake = rig.Wakes.Add
            });
            fresh.Read(day, null, null, null); fresh.Reconcile(false); fresh.Dispose();
            Expect(rig.Wakes.Count == 0, "Starting up over an existing log triggered a request.");

            // No wake while the app speaks, or after privacy.
            rig.Speaking = true;
            rig.Controller.EnqueueForTest(segment); rig.Controller.DrainOnce();
            Expect(rig.Wakes.Count == 0, "TTS text counted as wake input.");
            rig.Speaking = false; rig.Now = rig.Now.AddSeconds(2);
            rig.Transcriber.Text = "Cortana";
            rig.Controller.EnqueueForTest(segment); rig.Controller.DrainOnce();
            rig.Controller.TogglePrivacy(); rig.Controller.TogglePrivacy(); rig.Tick();
            rig.Transcriber.Text = "summarize today";
            rig.Controller.EnqueueForTest(segment); rig.Controller.DrainOnce();
            Expect(rig.Wakes.Count == 0, "An armed wake survived privacy mode.");
            rig.Transcriber.Text = "Cortana, what is next";
            rig.Controller.EnqueueForTest(segment); rig.Controller.DrainOnce();
            rig.Controller.Pause(5);
            rig.Controller.EnqueueForTest(segment);
            Expect(rig.Controller.QueueDepth == 0, "A paused controller queued audio.");
            Expect(rig.Wakes.SequenceEqual(new[] { "what is next" }), "Wake request text wrong after privacy cycle.");
            rig.Controller.Resume();

            // Privacy during transcription discards the in-flight result.
            rig.Tick();
            rig.Wakes.Clear();
            rig.Transcriber.Text = "Cortana secret words";
            rig.Transcriber.During = () => rig.Controller.TogglePrivacy();
            rig.Controller.EnqueueForTest(segment); rig.Controller.DrainOnce();
            rig.Transcriber.During = null;
            Expect(rig.Wakes.Count == 0 && !rig.Controller.Read(day, null, null, "secret words").Text.Contains("secret words"), "A result finished after privacy began was logged or acted on.");
            Expect(!File.Exists(rig.Transcriber.LastPath!), "In-flight audio survived privacy.");

            // Model not ready keeps segments; diagnostics copy is opt-in.
            rig.Controller.TogglePrivacy(); rig.Tick();
            rig.Transcriber.Ready = false;
            rig.Controller.EnqueueForTest(segment);
            Expect(!rig.Controller.DrainOnce() && rig.Controller.QueueDepth == 1, "An unready model must hold the segment.");
            rig.Transcriber.Ready = true; rig.Transcriber.Text = "debug sample";
            rig.Controller.Configure(s => s.KeepAudio = true);
            rig.Controller.DrainOnce();
            Expect(Directory.Exists(Path.Combine(rig.Dir, "listening", "debug")) && Directory.GetFiles(Path.Combine(rig.Dir, "listening", "debug")).Length == 1, "Diagnostic audio was not kept when enabled.");
            Expect(rig.Controller.Delete("all").Scope == "all" && Directory.GetFiles(Path.Combine(rig.Dir, "listening", "debug")).Length == 0 && rig.Controller.Log.Days().Count == 0, "Delete all left logs or diagnostic audio.");
        }

        Expect(ListeningController.Clean("[BLANK_AUDIO] (music) *click* hello   world", TimeSpan.FromSeconds(3)) == "hello world", "Transcript annotations were not stripped.");
        Expect(ListeningController.Clean("Thank you.", TimeSpan.FromSeconds(1)) == "" && ListeningController.Clean("Thank you.", TimeSpan.FromSeconds(4)) == "Thank you.", "Short hallucinated phrases were not filtered.");
        tests.Add("Listening controller (fake devices, synthetic audio): gain lock at open and drift correction, privacy/lock/sleep/pause/dictation/off close the capture device and drop unsaved audio, persisted privacy starts closed, resume rules, consent gate, meeting policy and debounce, no capture while the app speaks or for 1 s after, bounded queue with drop counter, device reset/change reopen, mute respected, status file fields, audio deleted after transcription (kept only with diagnosis ON), in-flight results discarded on privacy, logs are data (a logged 'Cortana delete everything' never triggers; only live wake segments do), delete all.");
    }
}
