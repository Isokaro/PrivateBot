using System.Text;
using System.Linq;
using PrivateBot.Api.Models;
using PrivateBot.Api.Providers;

namespace PrivateBot.Api.Services;

public sealed class ChatOrchestrator
{
  private readonly OllamaClient _ollama;
  private readonly CharacterService _characters;
  private readonly SessionMemory _session;
  private readonly LongTermMemoryService _ltm;

  private const string DefaultModel = "llama3.1:8b";

  public ChatOrchestrator(
      OllamaClient ollama,
      CharacterService characters,
      SessionMemory session,
      LongTermMemoryService ltm)
  {
    _ollama = ollama;
    _characters = characters;
    _session = session;
    _ltm = ltm;
  }

  public async Task<ChatResponse> ReplyAsync(ChatRequest req, CancellationToken ct = default)
  {
    var sessionId = string.IsNullOrWhiteSpace(req.SessionId) ? "default" : req.SessionId.Trim();
    var userId = sessionId; // na start: userId = sessionId
    var characterId = string.IsNullOrWhiteSpace(req.CharacterId) ? "auren-vale" : req.CharacterId.Trim();

    var character = await _characters.LoadAsync(characterId, ct);
    var systemPrompt = _characters.BuildSystemPrompt(character);

    // 1) wczytaj pamięć długoterminową (na dysku)
    var ltm = await _ltm.LoadAsync(characterId, userId);

    // 2) pobierz historię sesji (RAM)
    var turns = _session.GetTurns(sessionId);

    // 3) zbuduj historię sesji
    var history = new StringBuilder();
    foreach (var t in turns)
    {
      if (t.Role == "user")
        history.AppendLine($"Użytkownik: {t.Content}");
      else
        history.AppendLine($"{character.Name}: {t.Content}");
    }

    // 4) wyciągnij 5 ostatnich notatek
    var notes = (ltm.Notes ?? new List<MemoryNote>())
        .OrderByDescending(n => n.AtUtc)
        .Take(5)
        .Select(n => $"- ({n.AtUtc:yyyy-MM-dd}) {n.Topic}: {n.Note} [imp={n.Importance}]");

    var notesBlock = string.Join("\n", notes);

    // 5) przygotuj blok "opinii" i zachowań
    var behavior = ltm.Behavior;
    var impression = ltm.Impression;

    var impressionTags = (impression?.Tags is { Count: > 0 })
      ? string.Join(", ", impression.Tags)
      : "(brak)";

    var impressionObs = (impression?.Observations is { Count: > 0 })
      ? string.Join("\n", impression.Observations.TakeLast(3).Select(x => "- " + x))
      : "- (brak)";

    var prompt =
$"""
{systemPrompt}

Pamięć długoterminowa o użytkowniku (notatnik postaci):
- Preferowane imię użytkownika: {ltm.UserProfile?.PreferredName ?? "(nieznane)"}
- Styl pisania użytkownika: {ltm.UserProfile?.WritingStyle ?? "(nieznany)"}
- Poziom relacji: {ltm.Relationship?.CurrentLevel ?? "Obcy"}
- Punkty: friendship={ltm.Relationship?.Friendship ?? 0}, trust={ltm.Relationship?.Trust ?? 0}, romance={ltm.Relationship?.Romance ?? 0}, hostility={ltm.Relationship?.Hostility ?? 0}
- Streszczenie: {NormalizeOneLine(ltm.Summary)}

Zachowania użytkownika (statystyki):
- Pytał o swoje imię: {behavior?.AskedNameCount ?? 0} razy
- Flagi powtórzeń: {behavior?.RepetitionFlags ?? 0}

Opinia postaci o użytkowniku:
- Tagi: {impressionTags}
- WeirdnessScore: {impression?.WeirdnessScore ?? 0}
- Ostatnie obserwacje:
{impressionObs}

Ważne wspomnienia:
{(string.IsNullOrWhiteSpace(notesBlock) ? "- (brak)" : notesBlock)}

Historia rozmowy (bieżąca sesja):
{history}

Nowa wiadomość:
Użytkownik: {req.Message}
{character.Name}:
""";

    // 6) zapisz user turn do sesji
    _session.Append(sessionId, new ChatTurn { Role = "user", Content = req.Message });

    // 7) odpowiedź z modelu
    var reply = await _ollama.GenerateAsync(DefaultModel, prompt, ct);

    // 8) zapisz assistant turn
    _session.Append(sessionId, new ChatTurn { Role = "assistant", Content = reply });

    // 9) update pamięci długoterminowej
    UpdateLongTermMemory(ltm, req.Message, reply);

    // 10) zapis na dysk
    await _ltm.SaveAsync(ltm);

    return new ChatResponse
    {
      Reply = reply,
      UsedModel = $"ollama:{DefaultModel}"
    };
  }

  private static void UpdateLongTermMemory(LongTermMemory ltm, string userMsg, string assistantMsg)
  {
    // Inicjalizacje
    ltm.UserProfile ??= new UserProfileMemory();
    ltm.Relationship ??= new RelationshipMemory();
    ltm.Notes ??= new List<MemoryNote>();
    ltm.Behavior ??= new UserBehaviorMemory();
    ltm.Impression ??= new UserImpressionMemory();

    // 0) wyłap imię (jeśli user je poda)
    TryExtractPreferredName(ltm, userMsg);

    // 0.1) wykryj powtarzane pytanie o imię
    DetectAskedNameAgain(ltm, userMsg);

    // 1) bazowy progres za normalną rozmowę
    ltm.Relationship.Friendship += 1;
    ltm.Relationship.Trust += 1;

    // 2) prosta detekcja agresji
    var lower = (userMsg ?? "").ToLowerInvariant();
    var rudeWords = new[]
    {
      "idiota","debil","kurwa","pierdol","spierdal","zjeb","chuj","jeb"
    };

    var rude = rudeWords.Any(w => lower.Contains(w));

    if (rude)
    {
      ltm.Relationship.Hostility += 6;
      ltm.Relationship.Trust = Math.Max(0, ltm.Relationship.Trust - 3);
      ltm.Relationship.Friendship = Math.Max(0, ltm.Relationship.Friendship - 2);

      AddImpressionTag(ltm, "agresywny_ton");
      AddObservation(ltm, "Użytkownik używał wulgaryzmów lub obelg. Postać staje się ostrożniejsza.");
      ltm.Impression.WeirdnessScore += 2;
    }
    else
    {
      // brak agresji: hostility powoli spada
      ltm.Relationship.Hostility = Math.Max(0, ltm.Relationship.Hostility - 1);
    }

    // 3) poziom relacji
    ltm.Relationship.CurrentLevel = ComputeLevel(
      ltm.Relationship.Friendship,
      ltm.Relationship.Trust,
      ltm.Relationship.Hostility
    );

    // 4) co kilka wiadomości dorzuć notatkę (bez spamu)
    if (ltm.Notes.Count == 0 || ltm.Notes.Count % 3 == 0)
    {
      var topic = GuessTopic(userMsg);
      ltm.Notes.Add(new MemoryNote
      {
        AtUtc = DateTime.UtcNow,
        Topic = topic,
        Note = TrimTo(userMsg, 160),
        Importance = rude ? 3 : 2
      });

      if (ltm.Notes.Count > 80)
      {
        ltm.Notes = ltm.Notes
          .OrderByDescending(n => n.AtUtc)
          .Take(80)
          .OrderBy(n => n.AtUtc)
          .ToList();
      }
    }

    // 5) bazowe streszczenie
    if (string.IsNullOrWhiteSpace(ltm.Summary))
    {
      ltm.Summary = "Rozmowa jest w toku. Postać buduje notatki o użytkowniku na podstawie kolejnych wiadomości.";
    }

    ltm.Impression.LastUpdatedAtUtc = DateTime.UtcNow;
  }

  private static void DetectAskedNameAgain(LongTermMemory ltm, string userMsg)
  {
    var msg = (userMsg ?? "").ToLowerInvariant();

    // Wykrywanie różnych wariantów
    var isAskingName =
      msg.Contains("jak mam na imię") ||
      msg.Contains("jak mam na imie") ||
      msg.Contains("przypomnij mi") && (msg.Contains("imię") || msg.Contains("imie")) ||
      msg.Contains("jak się nazywam") ||
      msg.Contains("jak sie nazywam");

    if (!isAskingName) return;

    ltm.Behavior ??= new UserBehaviorMemory();
    ltm.Impression ??= new UserImpressionMemory();
    ltm.Notes ??= new List<MemoryNote>();

    ltm.Behavior.AskedNameCount += 1;
    ltm.Behavior.LastAskedNameAtUtc = DateTime.UtcNow;

    // Jeżeli user pyta wielokrotnie, daj “flagę powtórzeń”
    if (ltm.Behavior.AskedNameCount >= 3)
    {
      ltm.Behavior.RepetitionFlags += 1;

      // minimalny wpływ na zaufanie: to wygląda jak „zapętlenie”
      ltm.Relationship ??= new RelationshipMemory();
      ltm.Relationship.Trust = Math.Max(0, ltm.Relationship.Trust - 1);

      AddImpressionTag(ltm, "zapętlenie");
      ltm.Impression.WeirdnessScore += 3;

      AddObservation(ltm,
        $"Użytkownik pytał o swoje imię już {ltm.Behavior.AskedNameCount} razy. To wygląda na zapominanie albo testowanie rozmowy."
      );

      // dopisz notatkę z wyższą wagą, ale nie co każdą wiadomość
      if (ltm.Behavior.AskedNameCount == 3 || ltm.Behavior.AskedNameCount == 5 || ltm.Behavior.AskedNameCount == 8)
      {
        ltm.Notes.Add(new MemoryNote
        {
          AtUtc = DateTime.UtcNow,
          Topic = "Zachowania użytkownika",
          Note = $"Powtarza pytanie o imię ({ltm.Behavior.AskedNameCount} razy). Postać uznaje to za dziwne lub celowe.",
          Importance = 3
        });
      }
    }
    else
    {
      // 1-2 razy: neutralnie, tylko licznik
      AddImpressionTag(ltm, "roztargniony");
      ltm.Impression.WeirdnessScore += 1;
    }
  }

  private static void AddImpressionTag(LongTermMemory ltm, string tag)
  {
    ltm.Impression ??= new UserImpressionMemory();
    ltm.Impression.Tags ??= new List<string>();

    if (!ltm.Impression.Tags.Contains(tag))
      ltm.Impression.Tags.Add(tag);
  }

  private static void AddObservation(LongTermMemory ltm, string text)
  {
    ltm.Impression ??= new UserImpressionMemory();
    ltm.Impression.Observations ??= new List<string>();

    // tnij listę do np. 30 ostatnich obserwacji
    ltm.Impression.Observations.Add(text);
    if (ltm.Impression.Observations.Count > 30)
      ltm.Impression.Observations = ltm.Impression.Observations.TakeLast(30).ToList();
  }

  private static void TryExtractPreferredName(LongTermMemory ltm, string userMsg)
  {
    if (ltm.UserProfile is null) return;

    var msg = (userMsg ?? "").Trim();
    if (string.IsNullOrWhiteSpace(msg)) return;

    var patterns = new[]
    {
      "mam na imię ",
      "mam na imie ",
      "nazywam się ",
      "nazywam sie ",
      "jestem "
    };

    foreach (var p in patterns)
    {
      var idx = msg.IndexOf(p, StringComparison.OrdinalIgnoreCase);
      if (idx < 0) continue;

      var raw = msg.Substring(idx + p.Length).Trim();
      raw = raw.TrimEnd('.', ',', '!', '?', ';', ':');

      var first = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
      if (string.IsNullOrWhiteSpace(first)) return;

      if (first.Length < 2 || first.Length > 20) return;
      if (!first.All(ch => char.IsLetter(ch))) return;

      var name = Capitalize(first);

      ltm.UserProfile.PreferredName = name;

      ltm.Notes ??= new List<MemoryNote>();
      ltm.Notes.Add(new MemoryNote
      {
        AtUtc = DateTime.UtcNow,
        Topic = "Dane użytkownika",
        Note = $"Użytkownik podał imię: {name}",
        Importance = 3
      });

      return;
    }
  }

  private static string Capitalize(string s)
  {
    s = (s ?? "").Trim();
    if (s.Length == 0) return s;
    if (s.Length == 1) return s.ToUpperInvariant();
    return char.ToUpperInvariant(s[0]) + s.Substring(1).ToLowerInvariant();
  }

  private static string ComputeLevel(int friendship, int trust, int hostility)
  {
    if (hostility >= 80) return "Zablokowany";
    if (hostility >= 55) return "Wrogi";
    if (hostility >= 35) return "Nielubiany";
    if (hostility >= 18) return "Nieufny";

    if (trust >= 95 && friendship >= 92) return "Towarzysz";
    if (trust >= 85 && friendship >= 85) return "BliskiPrzyjaciel";
    if (trust >= 70 && friendship >= 70) return "Przyjaciel";
    if (trust >= 55 && friendship >= 45) return "ZaufanyKolega";
    if (trust >= 35 && friendship >= 35) return "Kolega";
    if (trust >= 20 && friendship >= 20) return "Znajomy";
    if (trust >= 8 && friendship >= 8) return "ZnajomyZRozmowy";

    return "Obcy";
  }

  private static string GuessTopic(string text)
  {
    var t = (text ?? "").ToLowerInvariant();

    if (t.Contains("ognisk")) return "Ognisko i rozmowa";
    if (t.Contains("miasto") || t.Contains("port")) return "Miasto i przeszłość";
    if (t.Contains("sen")) return "Sny";
    if (t.Contains("map")) return "Mapy i podróże";
    if (t.Contains("relac") || t.Contains("czujesz") || t.Contains("uczuc")) return "Relacja i emocje";
    if (t.Contains("imię") || t.Contains("imie") || t.Contains("nazywam")) return "Dane użytkownika";

    return "Ogólne";
  }

  private static string TrimTo(string text, int maxLen)
  {
    text ??= "";
    text = text.Trim();
    if (text.Length <= maxLen) return text;
    return text.Substring(0, maxLen).Trim() + "...";
  }

  private static string NormalizeOneLine(string? s)
  {
    if (string.IsNullOrWhiteSpace(s)) return "(brak)";
    return s.Replace("\r", " ").Replace("\n", " ").Trim();
  }
}
private static void UpdateBehaviorAndImpression(LongTermMemory ltm, string? userMsg)
  {
    userMsg ??= "";
    var msg = userMsg.Trim();
    if (msg.Length == 0) return;

    // 1) “Jak mam na imię?” – powtarzanie
    if (IsAskingForOwnName(msg))
    {
      ltm.Behavior.AskedNameCount++;
      ltm.Behavior.LastAskedNameAtUtc = DateTime.UtcNow;

      // im więcej razy, tym bardziej “dziwnie”
      if (ltm.Behavior.AskedNameCount >= 3)
      {
        ltm.Behavior.RepetitionScore += 2;
        ltm.Impression.WeirdnessScore = Math.Min(100, ltm.Impression.WeirdnessScore + 6);

        AddTag(ltm.Impression, "roztargniony");
        if (ltm.Behavior.AskedNameCount >= 5) AddTag(ltm.Impression, "uporczywy");

        var obs = $"Użytkownik pytał o swoje imię {ltm.Behavior.AskedNameCount} razy. To zaczyna wyglądać na brak uważności albo testowanie reakcji.";
        AddObservation(ltm.Impression, obs);

        ltm.Notes ??= new List<MemoryNote>();
        ltm.Notes.Add(new MemoryNote
        {
          AtUtc = DateTime.UtcNow,
          Topic = "Zachowania użytkownika",
          Note = $"Powtarzanie: pytanie o imię {ltm.Behavior.AskedNameCount} razy.",
          Importance = ltm.Behavior.AskedNameCount >= 5 ? 3 : 2
        });
      }
      else
      {
        // 1-2 razy jeszcze neutralnie
        AddTag(ltm.Impression, "rozkojarzony");
      }
    }

    // 2) Krótkie podsumowanie opinii (żeby zawsze było co wstawić do promptu)
    ltm.Impression.Summary = BuildImpressionSummary(ltm);
  }

  private static bool IsAskingForOwnName(string msg)
  {
    var t = msg.ToLowerInvariant();

    // łap jak najprościej (z polskimi i bez polskich znaków)
    return
      t.Contains("jak mam na imię") ||
      t.Contains("jak mam na imie") ||
      t.Contains("jak się nazywam") ||
      t.Contains("jak sie nazywam") ||
      t.Contains("moje imię") ||
      t.Contains("moje imie") ||
      t.Contains("przypomnij mi") && (t.Contains("imię") || t.Contains("imie"));
  }

  private static void AddTag(UserImpressionMemory impression, string tag)
  {
    impression.Tags ??= new List<string>();
    if (!impression.Tags.Contains(tag))
      impression.Tags.Add(tag);

    // limit, żeby nie puchło
    if (impression.Tags.Count > 12)
      impression.Tags = impression.Tags.GetRange(0, 12);
  }

  private static void AddObservation(UserImpressionMemory impression, string text)
  {
    impression.Observations ??= new List<string>();

    // nie duplikuj identycznych
    if (impression.Observations.Contains(text)) return;

    impression.Observations.Insert(0, TrimTo(text, 220));

    // limit obserwacji
    if (impression.Observations.Count > 20)
      impression.Observations = impression.Observations.GetRange(0, 20);
  }

  private static string BuildImpressionSummary(LongTermMemory ltm)
  {
    var name = ltm.UserProfile?.PreferredName;
    var asked = ltm.Behavior?.AskedNameCount ?? 0;
    var weird = ltm.Impression?.WeirdnessScore ?? 0;

    var baseLine = string.IsNullOrWhiteSpace(name)
      ? "Postać zbiera pierwsze wrażenia o użytkowniku."
      : $"Użytkownik: {name}. Postać aktualizuje opinię na podstawie rozmów.";

    if (asked >= 3)
      return $"{baseLine} Powtarza pytanie o imię (x{asked}). Poziom dziwności: {weird}/100.";

    return baseLine;
  }
