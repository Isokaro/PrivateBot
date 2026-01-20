using System;
using System.Collections.Generic;

namespace PrivateBot.Api.Models;

public sealed class LongTermMemory
{
  public string CharacterId { get; set; } = "";
  public string UserId { get; set; } = "";

  public UserProfileMemory UserProfile { get; set; } = new();
  public RelationshipMemory Relationship { get; set; } = new();

  public List<MemoryNote> Notes { get; set; } = new();
  public string Summary { get; set; } = "";

  // NOWE: zachowania + opinia
  public UserBehaviorMemory Behavior { get; set; } = new();
  public UserImpressionMemory Impression { get; set; } = new();
}

public sealed class UserProfileMemory
{
  public string? PreferredName { get; set; }
  public string? WritingStyle { get; set; }
  public List<string> TraitsObserved { get; set; } = new();
}

public sealed class RelationshipMemory
{
  public int Friendship { get; set; } = 0;
  public int Trust { get; set; } = 0;
  public int Romance { get; set; } = 0;
  public int Hostility { get; set; } = 0;
  public string CurrentLevel { get; set; } = "Obcy";
}

public sealed class MemoryNote
{
  public DateTime AtUtc { get; set; } = DateTime.UtcNow;
  public string Topic { get; set; } = "";
  public string Note { get; set; } = "";
  public int Importance { get; set; } = 1;
}

// Liczniki zachowań użytkownika (konkret, pod logikę)
public sealed class UserBehaviorMemory
{
  // Ile razy user pytał “jak mam na imię”
  public int AskedNameCount { get; set; } = 0;

  // Ogólny “spam / powtarzanie pytań” (możemy rozszerzać)
  public int RepetitionScore { get; set; } = 0;

  // Ostatni raz kiedy wykryliśmy to zachowanie
  public DateTime? LastAskedNameAtUtc { get; set; }
}

// “Opinia” postaci o użytkowniku (bardziej opisowo)
public sealed class UserImpressionMemory
{
  // 0..100 (umowne) – im wyżej, tym bardziej “dziwne / niepokojące”
  public int WeirdnessScore { get; set; } = 0;

  // krótkie etykiety (np. “roztargniony”, “uporczywy”)
  public List<string> Tags { get; set; } = new();

  // obserwacje narracyjne (1-2 zdania)
  public List<string> Observations { get; set; } = new();

  // zwięzły opis bieżącej opinii
  public string Summary { get; set; } = "";
}
