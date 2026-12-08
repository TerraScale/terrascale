using System.Buffers;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;
using TerraScale.Endpoints.Binding;

namespace TerraScale.Endpoints;

internal sealed class RequestBinder<TRequest>
    where TRequest : notnull
{
    private const int MaxPooledBufferCapacity = 65_536;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? sharedBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? sharedWriter;

    private readonly JsonTypeInfo<TRequest> typeInfo;
    private readonly JsonPropertyInfo[]? properties;
    private readonly Dictionary<string, ParameterPlan>? exact;
    private readonly Dictionary<string, ParameterPlan>? folded;
    private readonly HashSet<string>? memberNames;
    private readonly ParameterPlan[] plans = [];
    private readonly ParameterPlan[] queryOnly = [];
    private readonly IValidatableTypeInfo? validator;
    private readonly ValidationOptions? validationOptions;
    private readonly bool hasCachedEmpty;
    private readonly Bound<TRequest> cachedEmpty;

    internal RequestBinder(IServiceProvider services)
    {
        typeInfo = EndpointJson.GetRequestTypeInfo<TRequest>(services);
        if (typeInfo.Kind == JsonTypeInfoKind.Object)
        {
            var populate = typeInfo.PreferredPropertyObjectCreationHandling ?? typeInfo.Options.PreferredObjectCreationHandling;
            properties = [.. typeInfo.Properties.Where(property =>
                property.Set is not null
                || property.AssociatedParameter is not null
                || (property.Get is not null
                    && (property.ObjectCreationHandling ?? populate) == JsonObjectCreationHandling.Populate
                    && IsPopulatable(property)))];
            if (typeInfo.Properties.FirstOrDefault(property => RequestValues.IsQueryOnly(property) && !properties.Contains(property)) is { } unbound)
            {
                throw new InvalidOperationException(
                    $"{typeof(TRequest).Name}.{unbound.Name} is [QueryOnly] but has no setter, constructor parameter or populated getter to bind it.");
            }

            if (properties.FirstOrDefault(static property => RequestValues.IsQueryOnly(property) && !RequestValues.CanBindFromString(property)) is { } unbindable)
            {
                throw new InvalidOperationException(
                    $"{typeof(TRequest).Name}.{unbindable.Name} is [QueryOnly] but its type {unbindable.PropertyType.Name} cannot bind from a query string.");
            }

            exact = new(StringComparer.Ordinal);
            folded = new(StringComparer.OrdinalIgnoreCase);
            memberNames = new(typeInfo.Properties.Select(static property => property.Name), StringComparer.OrdinalIgnoreCase);
            var ambiguous = properties
                .GroupBy(static property => property.Name, StringComparer.OrdinalIgnoreCase)
                .Where(static group => group.Count() > 1)
                .Select(static group => group.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            plans = [.. properties.Where(RequestValues.CanBindFromString).Select(static (property, index) => new ParameterPlan(index, property))];
            queryOnly = [.. plans.Where(static plan => plan.QueryOnly)];
            foreach (var plan in plans)
            {
                exact.TryAdd(plan.Name, plan);
                if (!ambiguous.Contains(plan.Name))
                {
                    folded.TryAdd(plan.Name, plan);
                }
            }

            hasCachedEmpty = TryBuildCachedEmpty(typeInfo, out cachedEmpty);
        }

        if (services.GetService<IOptions<ValidationOptions>>()?.Value is { } options
            && options.TryGetValidatableTypeInfo(typeof(TRequest), out var info))
        {
            validator = info;
            validationOptions = options;
        }
    }

    internal IReadOnlyList<JsonPropertyInfo>? Properties => properties;

    internal bool Validates => validator is not null;

    internal ValueTask<Bound<TRequest>> BindAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (properties is null)
        {
            return EndpointJson.ReadBodyAsync(context, typeInfo, cancellationToken);
        }

        var request = context.Request;
        var hasBody = HasBody(context);
        var hasJson = hasBody && (EndpointJson.IsUtf8JsonContentType(request.ContentType) || request.HasJsonContentType());
        if (hasBody && !hasJson)
        {
            if (string.IsNullOrEmpty(request.ContentType) && request.ContentLength is null)
            {
                return BindEmptyOrUnsupportedAsync(request, cancellationToken);
            }

            return ValueTask.FromResult<Bound<TRequest>>(new UnsupportedMediaType("Expected a JSON request body."));
        }

        var parameters = CollectParameters(request);
        if (!hasJson)
        {
            return ValueTask.FromResult(parameters is null ? BindEmpty() : MergeJson(null, parameters, typeInfo.Options));
        }

        return queryOnly.Length == 0 && parameters is null
            ? EndpointJson.ReadJsonAsync(context, typeInfo, cancellationToken)
            : MergeAsync(request, parameters, cancellationToken);
    }

    private async ValueTask<Bound<TRequest>> BindEmptyOrUnsupportedAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var probe = new byte[1];
        if (await request.Body.ReadAsync(probe, cancellationToken).ConfigureAwait(false) > 0)
        {
            return new UnsupportedMediaType("Expected a JSON request body.");
        }

        var parameters = CollectParameters(request);
        return parameters is null ? BindEmpty() : MergeJson(null, parameters, typeInfo.Options);
    }

    internal async ValueTask<bool> ValidateAsync(
        HttpContext context,
        TRequest request,
        IAsyncEnumerable<ValidationResult>? rules,
        CancellationToken cancellationToken)
    {
        Dictionary<string, List<string>>? errors = null;
        if (validator is not null && validationOptions is not null && request is not null)
        {
            var validation = new ValidateContext { ValidationOptions = validationOptions, ServiceProvider = context.RequestServices };
            await validator.ValidateAsync(request, validation, cancellationToken).ConfigureAwait(false);
            if (validation.ValidationErrors is { Count: > 0 } found)
            {
                foreach (var (key, list) in found)
                {
                    foreach (var error in list)
                    {
                        Add(ref errors, key, error.ErrorMessage ?? "The request is invalid.");
                    }
                }
            }
        }

        if (rules is not null)
        {
            await foreach (var result in rules.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (result is null || result == ValidationResult.Success)
                {
                    continue;
                }

                var message = result.ErrorMessage ?? "The request is invalid.";
                var any = false;
                foreach (var member in result.MemberNames)
                {
                    Add(ref errors, member, message);
                    any = true;
                }

                if (!any)
                {
                    Add(ref errors, string.Empty, message);
                }
            }
        }

        if (errors is null)
        {
            return true;
        }

        var problem = errors.ToDictionary(static pair => pair.Key, static pair => pair.Value.ToArray(), StringComparer.Ordinal);
        var summary = errors.Values.SelectMany(static list => list).FirstOrDefault() ?? "The request is invalid.";
        await ApiErrors.WriteAsync(context, StatusCodes.Status400BadRequest, ApiErrors.ValidationCode, summary, problem).ConfigureAwait(false);
        return false;
    }

    private static void Add(ref Dictionary<string, List<string>>? errors, string key, string message)
    {
        errors ??= new(StringComparer.Ordinal);
        if (!errors.TryGetValue(key, out var messages))
        {
            errors[key] = messages = [];
        }

        messages.Add(message);
    }

    private Bound<TRequest> BindEmpty() => hasCachedEmpty ? cachedEmpty : DeserializeEmpty(typeInfo);

    private async ValueTask<Bound<TRequest>> MergeAsync(HttpRequest request, ParameterValues? parameters, CancellationToken cancellationToken)
    {
        var options = typeInfo.Options;
        var body = await ReadDocumentAsync(request, options, cancellationToken).ConfigureAwait(false);
        return body switch
        {
            Validation invalid => invalid,
            UnsupportedMediaType unsupported => unsupported,
            JsonDocument parsed => MergeJson(parsed, parameters, options),
        };
    }

    private Bound<TRequest> MergeJson(JsonDocument? parsedBody, ParameterValues? parameters, JsonSerializerOptions options)
    {
        var comparison = options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var buffer = RentBuffer();
        var useSharedWriter = options.MaxDepth == 0;
        var writer = useSharedWriter
            ? RentWriter(buffer)
            : new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = options.MaxDepth });
        try
        {
            using (parsedBody)
            {
                writer.WriteStartObject();
                if (parsedBody is not null)
                {
                    if (RejectCaseInsensitiveDuplicates(parsedBody.RootElement, options) is { } duplicate)
                    {
                        return duplicate;
                    }

                    foreach (var member in parsedBody.RootElement.EnumerateObject())
                    {
                        if (parameters?.IsRouteBound(member.Name, comparison) != true && !Names(queryOnly, member.Name, comparison))
                        {
                            member.WriteTo(writer);
                        }
                    }
                }

                if (parameters is not null)
                {
                    for (var position = 0; position < parameters.Count; position++)
                    {
                        var plan = parameters[position];
                        if (position < parameters.RouteCount)
                        {
                            plan.Write(writer, parameters.ValueOf(plan), fromRoute: true);
                        }
                        else if (plan.QueryOnly || !InBody(parsedBody, plan.Name, comparison))
                        {
                            plan.Write(writer, parameters.ValueOf(plan), fromRoute: false);
                        }
                    }
                }

                writer.WriteEndObject();
                writer.Flush();
            }

            return DeserializeBuffer(buffer.WrittenSpan, typeInfo);
        }
        finally
        {
            if (useSharedWriter)
            {
                ReturnWriter(writer);
            }
            else
            {
                writer.Dispose();
            }

            ReturnBuffer(buffer);
        }
    }

    private static ArrayBufferWriter<byte> RentBuffer()
    {
        var buffer = sharedBuffer;
        if (buffer is not null)
        {
            sharedBuffer = null;
            buffer.ResetWrittenCount();
            return buffer;
        }

        return new ArrayBufferWriter<byte>(256);
    }

    private static void ReturnBuffer(ArrayBufferWriter<byte> buffer)
    {
        buffer.ResetWrittenCount();
        if (buffer.Capacity <= MaxPooledBufferCapacity)
        {
            sharedBuffer = buffer;
        }
    }

    private static Utf8JsonWriter RentWriter(ArrayBufferWriter<byte> buffer)
    {
        var writer = sharedWriter;
        if (writer is not null)
        {
            sharedWriter = null;
            writer.Reset(buffer);
            return writer;
        }

        return new Utf8JsonWriter(buffer);
    }

    private static void ReturnWriter(Utf8JsonWriter writer)
    {
        writer.Reset();
        sharedWriter = writer;
    }

    private static Bound<TRequest> DeserializeEmpty(JsonTypeInfo<TRequest> info) =>
        DeserializeBuffer("{}"u8, info);

    private static Bound<TRequest> DeserializeBuffer(ReadOnlySpan<byte> utf8Json, JsonTypeInfo<TRequest> info)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize(utf8Json, info);
            return parsed is null ? new Validation("A request is required.") : parsed;
        }
        catch (JsonException exception)
        {
            var detail = exception.Path is { Length: > 2 } path && path.StartsWith("$.", StringComparison.Ordinal)
                ? $"The value of '{path[2..]}' is invalid."
                : "The request is invalid.";
            return new Validation(detail);
        }
        catch (Exception exception) when (EndpointJson.IsConverterFailure(exception))
        {
            return new Validation("The request is invalid.");
        }
    }

    private static bool TryBuildCachedEmpty(JsonTypeInfo<TRequest> info, out Bound<TRequest> result)
    {
        var bound = DeserializeEmpty(info);
        if (bound is Validation or UnsupportedMediaType)
        {
            result = bound;
            return true;
        }

        if (bound is TRequest instance && IsSafeImmutableInstance(info, instance))
        {
            result = bound;
            return true;
        }

        result = default;
        return false;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Conservative immutability check before caching a shared default request instance.")]
    private static bool IsSafeImmutableInstance(JsonTypeInfo<TRequest> info, TRequest instance)
    {
        for (var i = 0; i < info.Properties.Count; i++)
        {
            if (info.Properties[i].IsExtensionData)
            {
                return false;
            }
        }

        var type = typeof(TRequest);
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (!field.IsInitOnly && !field.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                return false;
            }

            if (!IsImmutableValue(field.FieldType, field.GetValue(instance)))
            {
                return false;
            }
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (property.SetMethod is { } setter
                && !setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsImmutableValue(Type declaredType, object? value)
    {
        if (value is null || value is string)
        {
            return true;
        }

        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        return type.IsPrimitive
            || type.IsEnum
            || type == typeof(decimal)
            || type == typeof(DateTime)
            || type == typeof(DateTimeOffset)
            || type == typeof(TimeSpan)
            || type == typeof(Guid)
            || type == typeof(DateOnly)
            || type == typeof(TimeOnly)
            || type == typeof(Half)
            || type == typeof(Int128)
            || type == typeof(UInt128);
    }

    private ParameterValues? CollectParameters(HttpRequest request)
    {
        if (plans.Length == 0)
        {
            return null;
        }

        ParameterValues? collected = null;
        if (request.HttpContext.Features.Get<IRouteValuesFeature>()?.RouteValues is { Count: > 0 } routeValues)
        {
            foreach (var (key, value) in routeValues)
            {
                if (TryFind(key, out var plan) && !plan.QueryOnly)
                {
                    (collected ??= new ParameterValues(plans.Length)).SetRoute(plan, Convert.ToString(value, CultureInfo.InvariantCulture));
                }
            }
        }

        if (request.QueryString.HasValue && (queryOnly.Length > 0 || RequestBinderMethods.IsBodyless(request.Method)))
        {
            var bodyless = RequestBinderMethods.IsBodyless(request.Method);
            foreach (var pair in new QueryStringEnumerable(request.QueryString.Value))
            {
                if (TryFind(pair.DecodeName().Span, out var plan) && (bodyless || plan.QueryOnly))
                {
                    (collected ??= new ParameterValues(plans.Length)).AddQuery(plan, pair.DecodeValue().ToString());
                }
            }
        }

        return collected;
    }

    private static bool InBody(JsonDocument? document, string name, StringComparison comparison)
    {
        if (document is null)
        {
            return false;
        }

        foreach (var member in document.RootElement.EnumerateObject())
        {
            if (string.Equals(member.Name, name, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private Validation? RejectCaseInsensitiveDuplicates(JsonElement root, JsonSerializerOptions options)
    {
        if (options.AllowDuplicateProperties || !options.PropertyNameCaseInsensitive || memberNames is null)
        {
            return null;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in root.EnumerateObject())
        {
            if (memberNames.Contains(member.Name) && !seen.Add(member.Name))
            {
                return new Validation("The JSON request body contains duplicate properties.");
            }
        }

        return null;
    }

    private static bool Names(ParameterPlan[] candidates, string name, StringComparison comparison)
    {
        foreach (var plan in candidates)
        {
            if (string.Equals(plan.Name, name, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static async ValueTask<Bound<JsonDocument>> ReadDocumentAsync(HttpRequest request, JsonSerializerOptions options, CancellationToken cancellationToken)
    {
        var encoding = EndpointJson.GetEncoding(request);
        if (encoding is null)
        {
            return EndpointJson.UnsupportedCharset();
        }

        var transcoded = encoding.CodePage == Encoding.UTF8.CodePage
            ? null
            : Encoding.CreateTranscodingStream(request.Body, encoding, Encoding.UTF8, leaveOpen: true);
        await using (transcoded)
        {
            var documentOptions = new JsonDocumentOptions
            {
                AllowTrailingCommas = options.AllowTrailingCommas,
                AllowDuplicateProperties = options.AllowDuplicateProperties,
                CommentHandling = options.ReadCommentHandling,
                MaxDepth = options.MaxDepth,
            };
            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(transcoded ?? request.Body, documentOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return new Validation("The JSON request body is invalid.");
            }
            catch (DecoderFallbackException)
            {
                return new Validation("The request body is not valid for its declared charset.");
            }
            catch (ArgumentException) when (transcoded is not null)
            {
                return new Validation("The request body is not valid for its declared charset.");
            }

            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            var kind = document.RootElement.ValueKind;
            document.Dispose();
            return kind == JsonValueKind.Null
                ? new Validation("A JSON request body is required.")
                : new Validation("The JSON request body must be an object.");
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "A trimmed interface list only hides a mutable collection interface, which makes the check conservative.")]
    private static bool IsPopulatable(JsonPropertyInfo property)
    {
        var type = property.PropertyType;
        if (type.IsValueType || type.IsArray || !property.Options.TryGetTypeInfo(type, out var contract))
        {
            return false;
        }

        if (contract.Kind == JsonTypeInfoKind.Object)
        {
            return !type.IsInterface;
        }

        if (contract.Kind is not (JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary)
            || type.Namespace == "System.Collections.Immutable"
            || (type.IsGenericType && type.GetGenericTypeDefinition() is var definition
                && (definition == typeof(System.Collections.ObjectModel.ReadOnlyCollection<>)
                    || definition == typeof(System.Collections.ObjectModel.ReadOnlyDictionary<,>))))
        {
            return false;
        }

        return IsMutableCollection(type) || (!type.IsInterface && type.GetInterfaces().Any(IsMutableCollection));

        static bool IsMutableCollection(Type candidate) =>
            candidate == typeof(System.Collections.IList)
            || candidate == typeof(System.Collections.IDictionary)
            || candidate == typeof(System.Collections.Queue)
            || candidate == typeof(System.Collections.Stack)
            || (candidate.IsGenericType && candidate.GetGenericTypeDefinition() is var generic
                && (generic == typeof(ICollection<>) || generic == typeof(IList<>) || generic == typeof(ISet<>) || generic == typeof(IDictionary<,>)
                    || generic == typeof(Queue<>) || generic == typeof(Stack<>)
                    || generic == typeof(System.Collections.Concurrent.ConcurrentQueue<>)
                    || generic == typeof(System.Collections.Concurrent.ConcurrentStack<>)));
    }

    private bool TryFind(string key, [NotNullWhen(true)] out ParameterPlan? plan)
    {
        if (exact is not null && exact.TryGetValue(key, out plan))
        {
            return true;
        }

        if (folded is not null && folded.TryGetValue(key, out plan))
        {
            return true;
        }

        plan = null;
        return false;
    }

    private bool TryFind(ReadOnlySpan<char> key, [NotNullWhen(true)] out ParameterPlan? plan)
    {
        if (exact is not null && exact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key, out plan))
        {
            return true;
        }

        if (folded is not null && folded.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key, out plan))
        {
            return true;
        }

        plan = null;
        return false;
    }

    private static bool HasBody(HttpContext context) =>
        context.Request.ContentLength > 0
        || context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true;
}
