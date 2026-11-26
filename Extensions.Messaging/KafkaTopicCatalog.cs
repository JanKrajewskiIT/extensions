using System.Collections.Immutable;

namespace Extensions.Messaging;

public sealed class KafkaTopicCatalog
{
	private readonly object gate = new();
	private readonly HashSet<string> names = [with(StringComparer.Ordinal)];
	private const int MaximumTopics = 128;
	private const int MaximumTopicLength = 249;

	public void Register(string name)
	{
		if (!IsValidName(name))
		{
			throw new ArgumentException("A topic requires a bounded ASCII name.", nameof(name));
		}

		lock (gate)
		{
			if (names.Count >= MaximumTopics && !names.Contains(name))
			{
				throw new InvalidOperationException("The topic catalog exceeds its registration bound.");
			}

			_ = names.Add(name);
		}
	}

	internal static bool IsValidName(string? name)
	{
		return !string.IsNullOrWhiteSpace(name) && name.Length <= MaximumTopicLength &&
		name is not ("." or "..") && name.All(value => char.IsAsciiLetterOrDigit(value) || value is '.' or '_' or '-');
	}

	public ImmutableArray<string> Snapshot()
	{
		lock (gate)
		{
			return [.. names.Order(StringComparer.Ordinal)];
		}
	}
}
