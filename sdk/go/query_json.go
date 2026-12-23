package terrascale

import "strconv"

func appendSortSpecs(b []byte, sorts []SortSpec) ([]byte, error) {
	b = append(b, '[')
	for i := range sorts {
		if i > 0 {
			b = append(b, ',')
		}
		var err error
		if b, err = appendSortSpec(b, &sorts[i]); err != nil {
			return nil, err
		}
	}
	return append(b, ']'), nil
}

func appendStrings(b []byte, values []string) []byte {
	b = append(b, '[')
	for i, v := range values {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendJSONString(b, v)
	}
	return append(b, ']')
}

func appendIncludeSpecs(b []byte, specs []IncludeSpec) ([]byte, error) {
	b = append(b, '[')
	for i := range specs {
		if i > 0 {
			b = append(b, ',')
		}
		var err error
		if b, err = specs[i].AppendJSON(b); err != nil {
			return nil, err
		}
	}
	return append(b, ']'), nil
}

func (s *IncludeSpec) AppendJSON(b []byte) ([]byte, error) {
	b = append(b, `{"relation":`...)
	b = appendJSONString(b, s.Relation)
	if s.As != "" {
		b = append(b, `,"as":`...)
		b = appendJSONString(b, s.As)
	}
	var err error
	if s.Where != nil {
		b = append(b, `,"where":`...)
		if b, err = s.Where.AppendJSON(b); err != nil {
			return nil, err
		}
	}
	if len(s.Sort) > 0 {
		b = append(b, `,"sort":`...)
		if b, err = appendSortSpecs(b, s.Sort); err != nil {
			return nil, err
		}
	}
	if s.Limit != nil {
		b = append(b, `,"limit":`...)
		b = strconv.AppendInt(b, int64(*s.Limit), 10)
	}
	if len(s.Include) > 0 {
		b = append(b, `,"include":`...)
		if b, err = appendIncludeSpecs(b, s.Include); err != nil {
			return nil, err
		}
	}
	return append(b, '}'), nil
}

func (r *QueryRequest) AppendJSON(b []byte) ([]byte, error) {
	b = append(b, '{')
	start := len(b)
	field := func(name string) {
		if len(b) > start {
			b = append(b, ',')
		}
		b = append(b, name...)
	}
	var err error
	if r.Where != nil {
		field(`"where":`)
		if b, err = r.Where.AppendJSON(b); err != nil {
			return nil, err
		}
	}
	if len(r.Sort) > 0 {
		field(`"sort":`)
		if b, err = appendSortSpecs(b, r.Sort); err != nil {
			return nil, err
		}
	}
	if len(r.Include) > 0 {
		field(`"include":`)
		if b, err = appendIncludeSpecs(b, r.Include); err != nil {
			return nil, err
		}
	}
	if len(r.SelectExprs) > 0 {
		field(`"select":`)
		if b, err = appendSelect(b, r.Select, r.SelectExprs); err != nil {
			return nil, err
		}
	} else if len(r.Select) > 0 {
		field(`"select":`)
		b = appendStrings(b, r.Select)
	}
	if r.Limit != nil {
		field(`"limit":`)
		b = strconv.AppendInt(b, int64(*r.Limit), 10)
	}
	if r.Offset != nil {
		field(`"offset":`)
		b = strconv.AppendInt(b, int64(*r.Offset), 10)
	}
	if r.Cursor != "" {
		field(`"cursor":`)
		b = appendJSONString(b, r.Cursor)
	}
	if r.IncludeTotal != nil {
		field(`"includeTotal":`)
		b = strconv.AppendBool(b, *r.IncludeTotal)
	}
	return append(b, '}'), nil
}
