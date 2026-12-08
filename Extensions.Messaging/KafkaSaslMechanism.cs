namespace Extensions.Messaging;

public enum KafkaSaslMechanism
{
	Gssapi,
	Plain,
	ScramSha256,
	ScramSha512,
	OAuthBearer,
}
