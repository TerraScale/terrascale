package terrascale

type IncludeBuilder struct {
	relation string
	alias    string
	where    *filterLink
	sort     *sortLink
	include  []IncludeSpec
	limit    int
	hasLimit bool
}

func NewInclude(relation string) *IncludeBuilder {
	return &IncludeBuilder{relation: relation}
}

func (b *IncludeBuilder) clone() *IncludeBuilder {
	nb := *b
	return &nb
}

func (b *IncludeBuilder) As(alias string) *IncludeBuilder {
	nb := b.clone()
	nb.alias = alias
	return nb
}

func (b *IncludeBuilder) Where(node FilterNode) *IncludeBuilder {
	nb := b.clone()
	l := pushFilterLink(cloneFilterLinkRoot(b.where, OpAnd), OpAnd, node)
	nb.where = &l
	return nb
}

func (b *IncludeBuilder) WhereEq(field string, value any) *IncludeBuilder {
	return b.Where(Eq(field, value))
}

func (b *IncludeBuilder) Sort(field string, dir SortDirection) *IncludeBuilder {
	nb := b.clone()
	l := pushSortLink(b.sort, SortSpec{Field: field, Direction: normalizeSortDirection(dir)})
	nb.sort = &l
	return nb
}

func (b *IncludeBuilder) SortAsc(field string) *IncludeBuilder {
	return b.Sort(field, Asc)
}

func (b *IncludeBuilder) SortDesc(field string) *IncludeBuilder {
	return b.Sort(field, Desc)
}

func (b *IncludeBuilder) Limit(n int) *IncludeBuilder {
	nb := b.clone()
	nb.limit = n
	nb.hasLimit = true
	return nb
}

func (b *IncludeBuilder) Include(rel string, fn func(*IncludeBuilder) *IncludeBuilder) *IncludeBuilder {
	nb := b.clone()
	nb.include = appendOne(b.include, buildIncludeSpec(rel, fn))
	return nb
}

func (b *IncludeBuilder) Build() IncludeSpec {
	spec := IncludeSpec{
		Relation: b.relation,
		As:       b.alias,
		Where:    b.where.materialize(),
		Sort:     b.sort.slice(),
	}
	if b.hasLimit {
		spec.Limit = Int(b.limit)
	}
	if len(b.include) > 0 {
		spec.Include = make([]IncludeSpec, len(b.include))
		for i := range b.include {
			spec.Include[i] = cloneInclude(&b.include[i], false)
		}
	}
	return spec
}

func buildIncludeSpec(rel string, fn func(*IncludeBuilder) *IncludeBuilder) IncludeSpec {
	b := NewInclude(rel)
	if fn != nil {
		if next := fn(b); next != nil {
			b = next
		}
	}
	return b.Build()
}
