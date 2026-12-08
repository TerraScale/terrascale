package terrascale

import "encoding/json"

type liveCut struct {
	name string
	pos  *LiveWatermark
}

type liveFrameHead struct {
	w    *LiveWatermark
	cuts []liveCut
	sid  string
}

func (h *liveFrameHead) position(name string) *LiveWatermark {
	for i := range h.cuts {
		if h.cuts[i].name == name {
			return h.cuts[i].pos
		}
	}
	return h.w
}

func decodeCuts(w *LiveWatermark, raw []byte) []liveCut {
	if firstJSONByte(raw) != '{' {
		return nil
	}
	var cuts []liveCut
	if !scanJSONObject(raw, func(alias string, entry []byte) bool {
		for i := range cuts {
			if cuts[i].name == alias {
				return true
			}
		}
		if pos, ok := decodeCut(w, entry); ok {
			cuts = append(cuts, liveCut{name: alias, pos: pos})
		}
		return true
	}) {
		return nil
	}
	return cuts
}

func decodeCut(w *LiveWatermark, raw []byte) (*LiveWatermark, bool) {
	if firstJSONByte(raw) != '{' {
		return nil, false
	}
	var s, e json.Number
	var over map[string]json.Number
	var seen [3]bool
	ok := scanJSONObject(raw, func(key string, v []byte) bool {
		name, known := knownJSONKey(key, "s", "e", "vv")
		switch {
		case !known:
			return false
		case name == "s", name == "e":
			slot := 0
			if name == "e" {
				slot = 1
			}
			if seen[slot] || !isJSONNumberStart(v[0]) {
				return false
			}
			seen[slot] = true
			if slot == 0 {
				s = json.Number(v)
			} else {
				e = json.Number(v)
			}
		case name == "vv":
			if seen[2] || v[0] != '{' {
				return false
			}
			seen[2] = true
			var vok bool
			over, vok = fastVector(v)
			return vok
		}
		return true
	})
	if !ok || !seen[0] {
		return nil, false
	}
	return cutWatermark(w, s, e, over), true
}

func cutWatermark(w *LiveWatermark, s, e json.Number, over map[string]json.Number) *LiveWatermark {
	pos := &LiveWatermark{E: w.E, N: w.N, S: s, VV: make(map[string]json.Number, len(w.VV)+len(over))}
	if e != "" {
		pos.E = e
	}
	for node, seq := range w.VV {
		pos.VV[node] = seq
	}
	for node, seq := range over {
		if seq == "0" {
			delete(pos.VV, node)
			continue
		}
		pos.VV[node] = seq
	}
	pos.VV[w.N] = s
	return pos
}
