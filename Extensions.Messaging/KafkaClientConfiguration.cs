namespace Extensions.Messaging;

internal static class KafkaClientConfiguration
{
	public static Dictionary<string, object?> Create(KafkaOptions settings)
	{
		ArgumentNullException.ThrowIfNull(settings);
		Dictionary<string, object?> configuration = new(StringComparer.Ordinal)
		{
			["bootstrap.servers"] = settings.BootstrapServers,
			["security.protocol"] = settings.SecurityProtocol.ToString(),
		};
		if (settings.SaslMechanism is { } mechanism)
		{
			configuration["sasl.mechanism"] = mechanism switch
			{
				KafkaSaslMechanism.Gssapi => "GSSAPI",
				KafkaSaslMechanism.Plain => "PLAIN",
				KafkaSaslMechanism.ScramSha256 => "SCRAM-SHA-256",
				KafkaSaslMechanism.ScramSha512 => "SCRAM-SHA-512",
				KafkaSaslMechanism.OAuthBearer => "OAUTHBEARER",
				_ => throw new ArgumentOutOfRangeException(nameof(settings), "The SASL mechanism is not supported."),
			};
		}

		if (settings.Username is not null)
		{
			configuration["sasl.username"] = settings.Username;
		}

		if (settings.Password is not null)
		{
			configuration["sasl.password"] = settings.Password;
		}

		if (settings.SslCaLocation is not null)
		{
			configuration["ssl.ca.location"] = settings.SslCaLocation;
		}

		return configuration;
	}
}
