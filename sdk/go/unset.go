package terrascale

const unsetLinearLimit = 16

type unsetMessages struct {
	list  string
	entry string
}

var (
	collectionUnsetMessages = unsetMessages{
		list:  `"$unset" must be an array of field names.`,
		entry: `"$unset" entries must be non-empty field name strings.`,
	}
	livePatchUnsetMessages = unsetMessages{
		list:  "patch.$unset must be an array of field names.",
		entry: "patch.$unset entries must be non-empty field names.",
	}
	liveOptionUnsetMessages = unsetMessages{
		list:  "options.unset must be an array of field names.",
		entry: "options.unset entries must be non-empty field names.",
	}
)

func unsetSourceLen(source any) (int, bool) {
	switch v := source.(type) {
	case []string:
		return len(v), true
	case []any:
		return len(v), true
	}
	return 0, false
}

func isNilUnsetSlice(source any) bool {
	switch v := source.(type) {
	case []string:
		return v == nil
	case []any:
		return v == nil
	}
	return false
}

func newUnsetSeen(total int) map[string]struct{} {
	if total > unsetLinearLimit {
		return make(map[string]struct{}, total)
	}
	return nil
}

func appendUnsetSource(merged []string, seen map[string]struct{}, source any, msg *unsetMessages) ([]string, map[string]struct{}, *SdkError) {
	switch list := source.(type) {
	case []string:
		return appendUnsetStrings(merged, seen, list, msg)
	case []any:
		for _, item := range list {
			field, ok := item.(string)
			if !ok {
				return merged, seen, validationError(msg.entry)
			}
			if merged, seen, ok = appendUnset(merged, seen, field); !ok {
				return merged, seen, validationError(msg.entry)
			}
		}
		return merged, seen, nil
	}
	return merged, seen, validationError(msg.list)
}

func appendUnsetStrings(merged []string, seen map[string]struct{}, list []string, msg *unsetMessages) ([]string, map[string]struct{}, *SdkError) {
	for _, field := range list {
		var ok bool
		if merged, seen, ok = appendUnset(merged, seen, field); !ok {
			return merged, seen, validationError(msg.entry)
		}
	}
	return merged, seen, nil
}

func appendUnset(merged []string, seen map[string]struct{}, entry string) ([]string, map[string]struct{}, bool) {
	if trimJSSpace(entry) == "" {
		return merged, seen, false
	}
	if seen == nil && len(merged) >= unsetLinearLimit {
		seen = make(map[string]struct{}, len(merged)*2)
		for _, existing := range merged {
			seen[existing] = struct{}{}
		}
	}
	if seen != nil {
		if _, dup := seen[entry]; dup {
			return merged, seen, true
		}
		seen[entry] = struct{}{}
		return append(merged, entry), seen, true
	}
	for _, existing := range merged {
		if existing == entry {
			return merged, seen, true
		}
	}
	return append(merged, entry), seen, true
}

func MergeUnsetPatch(patch Patch, unset []string) (Patch, error) {
	if patch == nil {
		return nil, invalidDocumentError("Update patch must be a JSON object.")
	}
	existing, has := patch["$unset"]
	n := 0
	if has {
		var ok bool
		if n, ok = unsetSourceLen(existing); !ok {
			return nil, validationError(collectionUnsetMessages.list)
		}
	}
	if n == 0 && len(unset) == 0 {
		if has && isNilUnsetSlice(existing) {
			out := make(Patch, len(patch))
			for k, v := range patch {
				out[k] = v
			}
			out["$unset"] = []string{}
			return out, nil
		}
		return patch, nil
	}
	msg := &collectionUnsetMessages
	merged := make([]string, 0, n+len(unset))
	seen := newUnsetSeen(n + len(unset))
	var err *SdkError
	if n > 0 {
		if merged, seen, err = appendUnsetSource(merged, seen, existing, msg); err != nil {
			return nil, err
		}
	}
	if merged, _, err = appendUnsetStrings(merged, seen, unset, msg); err != nil {
		return nil, err
	}
	if len(unset) == 0 && len(merged) == n {
		return patch, nil
	}
	out := make(Patch, len(patch)+1)
	for k, v := range patch {
		out[k] = v
	}
	out["$unset"] = merged
	return out, nil
}

func mergeUnsetLive(fromPatch any, present bool, fromOptions []string) ([]string, *SdkError) {
	if !present && fromOptions == nil {
		return nil, nil
	}
	var out []string
	var seen map[string]struct{}
	var err *SdkError
	if present {
		if out, seen, err = appendUnsetSource(out, seen, fromPatch, &livePatchUnsetMessages); err != nil {
			return nil, err
		}
	}
	if fromOptions != nil {
		if out, _, err = appendUnsetStrings(out, seen, fromOptions, &liveOptionUnsetMessages); err != nil {
			return nil, err
		}
	}
	return out, nil
}
