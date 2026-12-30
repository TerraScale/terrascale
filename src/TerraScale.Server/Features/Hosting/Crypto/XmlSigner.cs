using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal sealed record XmlSignedDocument(byte[] Bytes);
internal readonly union XmlSignOutcome(XmlSignedDocument, HostFailure);

internal static class XmlSigner
{
    public const int MaxXmlBytes = 1024 * 1024;
    private const int MaxXmlDepth = 256;
    private const int MaxEntityCharacters = 1024;
    private const int MaxReferenceIdLength = 256;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    public static XmlSignOutcome Sign(ReadOnlyMemory<byte> xmlBytes, string referenceId, bool useSha256, X509Certificate2 certificate)
    {
        if (xmlBytes.Length == 0)
        {
            return HostFailure.Invalid("XML input must not be empty.");
        }

        if (xmlBytes.Length > MaxXmlBytes)
        {
            return HostFailure.Limit("XML input exceeds the 1 MiB limit.");
        }

        if (!IsValidReferenceId(referenceId))
        {
            return HostFailure.Invalid("Invalid referenceId.");
        }

        if (xmlBytes.Span.StartsWith(Utf8Bom))
        {
            return HostFailure.Invalid("XML input must not include a UTF-8 byte order mark.");
        }

        string xml;
        try
        {
            xml = StrictUtf8.GetString(xmlBytes.Span);
        }
        catch (DecoderFallbackException)
        {
            return HostFailure.Invalid("XML input must be valid UTF-8.");
        }

        XmlDocument document;
        try
        {
            document = LoadSafeXml(xml);
        }
        catch (XmlException)
        {
            return HostFailure.Invalid("XML input is malformed or uses disallowed features.");
        }

        if (document.FirstChild is XmlDeclaration declaration
            && !string.IsNullOrEmpty(declaration.Encoding)
            && !declaration.Encoding.Equals("UTF-8", StringComparison.OrdinalIgnoreCase))
        {
            return HostFailure.Invalid("XML declaration encoding must be UTF-8.");
        }

        return FindUniqueTarget(document, referenceId) switch
        {
            XmlElementFound found => SignTarget(document, found.Element, referenceId, useSha256, certificate),
            HostFailure failure => failure,
        };
    }

    private static XmlSignOutcome SignTarget(XmlDocument document, XmlElement targetElement, string referenceId, bool useSha256, X509Certificate2 certificate)
    {
        if (targetElement.ParentNode is not XmlElement parentElement)
        {
            return HostFailure.Invalid("Referenced element must have a parent element.");
        }

        var algorithmName = useSha256 ? "rsa-sha256" : "rsa-sha1";
        using var rsa = certificate.GetRSAPrivateKey();
        if (rsa is null)
        {
            return HostFailure.Invalid($"Certificate key type does not match algorithm '{algorithmName}'.");
        }

        try
        {
            var signedXml = new SignedXml(document)
            {
                SigningKey = rsa,
            };
            signedXml.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigC14NTransformUrl;
            signedXml.SignedInfo.SignatureMethod = useSha256 ? SignedXml.XmlDsigRSASHA256Url : SignedXml.XmlDsigRSASHA1Url;

            var reference = new Reference($"#{referenceId}")
            {
                DigestMethod = useSha256 ? SignedXml.XmlDsigSHA256Url : SignedXml.XmlDsigSHA1Url,
            };
            reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
            reference.AddTransform(new XmlDsigC14NTransform());
            signedXml.AddReference(reference);

            var keyInfo = new KeyInfo();
            keyInfo.AddClause(new KeyInfoX509Data(certificate));
            signedXml.KeyInfo = keyInfo;

            signedXml.ComputeSignature();
            var imported = document.ImportNode(signedXml.GetXml(), deep: true);
            parentElement.InsertAfter(imported, targetElement);
        }
        catch (CryptographicException)
        {
            return HostFailure.Invalid("Failed to sign XML document.");
        }
        catch (XmlException)
        {
            return HostFailure.Invalid("Failed to construct XML signature.");
        }

        var signedBytes = StrictUtf8.GetBytes(document.OuterXml);
        return new XmlSignedDocument(signedBytes);
    }

    private static XmlDocument LoadSafeXml(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes,
            MaxCharactersFromEntities = MaxEntityCharacters,
            IgnoreComments = true,
            CheckCharacters = true,
            CloseInput = true,
        };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var document = new XmlDocument
        {
            PreserveWhitespace = true,
            XmlResolver = null,
        };
        document.Load(reader);
        return document;
    }

    private static TargetOutcome FindUniqueTarget(XmlDocument document, string referenceId)
    {
        if (document.DocumentElement is null)
        {
            return HostFailure.Invalid("XML input has no root element.");
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        XmlElement? target = null;
        var matchCount = 0;

        var stack = new Stack<(XmlElement Element, int Depth)>();
        stack.Push((document.DocumentElement, 1));

        while (stack.Count > 0)
        {
            var (element, depth) = stack.Pop();
            if (depth > MaxXmlDepth)
            {
                return HostFailure.Limit("XML nesting depth exceeds the allowed limit.");
            }

            if (element.Attributes is not null)
            {
                foreach (XmlAttribute attribute in element.Attributes)
                {
                    if (!attribute.LocalName.Equals("id", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!seenIds.Add(attribute.Value))
                    {
                        return HostFailure.Invalid("XML contains duplicate ID attributes.");
                    }

                    if (string.Equals(attribute.Value, referenceId, StringComparison.Ordinal))
                    {
                        if (attribute.NamespaceURI.Length != 0 || attribute.LocalName is not ("Id" or "id" or "ID"))
                        {
                            return HostFailure.Invalid("Referenced Id attribute must be an unqualified Id, id, or ID attribute.");
                        }

                        target = element;
                        matchCount++;
                    }
                }
            }

            for (var child = element.LastChild; child is not null; child = child.PreviousSibling)
            {
                if (child is XmlElement childElement)
                {
                    stack.Push((childElement, depth + 1));
                }
            }
        }

        if (matchCount == 0 || target is null)
        {
            return HostFailure.Invalid("Referenced Id was not found in the XML document.");
        }

        if (matchCount > 1)
        {
            return HostFailure.Invalid("XML contains duplicate elements with the referenced Id.");
        }

        return new XmlElementFound(target);
    }

    private static bool IsValidReferenceId(string referenceId)
    {
        if (referenceId.Length is 0 or > MaxReferenceIdLength)
        {
            return false;
        }

        foreach (var ch in referenceId)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '#' or '<' or '>' or '"' or '\'' or '/' or '\\' or '&')
            {
                return false;
            }
        }

        return true;
    }

    private sealed record XmlElementFound(XmlElement Element);
    private readonly union TargetOutcome(XmlElementFound, HostFailure);
}
