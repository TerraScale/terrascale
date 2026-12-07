package terrascale

import (
	"bytes"
	"encoding/json"
	"errors"
	"reflect"
	"strconv"
	"sync"
)

const maxExactInteger = 1 << 53

var (
	exactPlans    sync.Map
	numberType    = reflect.TypeFor[json.Number]()
	errTrailingJS = errors.New("invalid character after top-level value")
)

func integerLiteral(text []byte) bool {
	for _, c := range text {
		if c == '.' || c == 'e' || c == 'E' {
			return false
		}
	}
	return len(text) > 0
}

func boxNumber(text []byte, f float64) any {
	if (f >= maxExactInteger || f <= -maxExactInteger) && integerLiteral(text) {
		return json.Number(text)
	}
	return boxFloat(f)
}

func exactNumber(n json.Number) any {
	f, err := strconv.ParseFloat(string(n), 64)
	if err != nil {
		return n
	}
	return boxNumber([]byte(n), f)
}

func unmarshalExact(data []byte, out any) error {
	t := reflect.TypeOf(out)
	if t == nil || !holdsAny(t) {
		return json.Unmarshal(data, out)
	}
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.UseNumber()
	if err := dec.Decode(out); err != nil {
		return err
	}
	if rest := data[dec.InputOffset():]; firstJSONByte(rest) != 0 {
		return errTrailingJS
	}
	exactValue(reflect.ValueOf(out))
	return nil
}

func exactAny(v any) any {
	switch x := v.(type) {
	case json.Number:
		return exactNumber(x)
	case map[string]any:
		for k, e := range x {
			x[k] = exactAny(e)
		}
	case []any:
		for i, e := range x {
			x[i] = exactAny(e)
		}
	}
	return v
}

func exactValue(v reflect.Value) {
	switch v.Kind() {
	case reflect.Interface:
		if v.IsNil() {
			return
		}
		inner := v.Elem()
		if inner.Type() == numberType || inner.Kind() == reflect.Map || inner.Kind() == reflect.Slice {
			fixed := reflect.ValueOf(exactAny(v.Interface()))
			if v.CanSet() && fixed.Type().AssignableTo(v.Type()) {
				v.Set(fixed)
			}
			return
		}
		exactValue(inner)
	case reflect.Pointer:
		if !v.IsNil() && holdsAny(v.Type().Elem()) {
			exactValue(v.Elem())
		}
	case reflect.Struct:
		for i := range v.NumField() {
			if f := v.Field(i); f.CanSet() && holdsAny(f.Type()) {
				exactValue(f)
			}
		}
	case reflect.Slice, reflect.Array:
		if !holdsAny(v.Type().Elem()) {
			return
		}
		for i := range v.Len() {
			exactValue(v.Index(i))
		}
	case reflect.Map:
		if !holdsAny(v.Type().Elem()) {
			return
		}
		if m, ok := v.Interface().(map[string]any); ok {
			exactAny(m)
			return
		}
		iter := v.MapRange()
		for iter.Next() {
			e := reflect.New(v.Type().Elem()).Elem()
			e.Set(iter.Value())
			exactValue(e)
			v.SetMapIndex(iter.Key(), e)
		}
	}
}

func holdsAny(t reflect.Type) bool {
	if cached, ok := exactPlans.Load(t); ok {
		return cached.(bool)
	}
	result := scanAny(t, map[reflect.Type]bool{})
	exactPlans.Store(t, result)
	return result
}

func scanAny(t reflect.Type, seen map[reflect.Type]bool) bool {
	if seen[t] {
		return false
	}
	seen[t] = true
	switch t.Kind() {
	case reflect.Interface:
		return true
	case reflect.Pointer, reflect.Slice, reflect.Array, reflect.Map:
		return scanAny(t.Elem(), seen)
	case reflect.Struct:
		for i := range t.NumField() {
			if f := t.Field(i); f.IsExported() && scanAny(f.Type, seen) {
				return true
			}
		}
	}
	return false
}
