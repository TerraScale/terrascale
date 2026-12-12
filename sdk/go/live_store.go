package terrascale

import (
	"slices"
	"sync"
	"sync/atomic"
)

type LiveStatus string

const (
	LiveStatusConnecting   LiveStatus = "connecting"
	LiveStatusLive         LiveStatus = "live"
	LiveStatusReconnecting LiveStatus = "reconnecting"
	LiveStatusError        LiveStatus = "error"
	LiveStatusClosed       LiveStatus = "closed"
)

type LiveQueryKind string

const (
	LiveKindQuery     LiveQueryKind = "query"
	LiveKindDoc       LiveQueryKind = "doc"
	LiveKindAggregate LiveQueryKind = "aggregate"
	LiveKindSearch    LiveQueryKind = "search"
)

type liveDeltaOutcome string

const (
	liveDeltaApplied liveDeltaOutcome = "applied"
	liveDeltaResync  liveDeltaOutcome = "resync"
	liveDeltaDigest  liveDeltaOutcome = "digest"
)

type LiveRow struct {
	StoredDocument[Document]
	Pending bool `json:"pending,omitempty"`
}

type LiveSnapshot struct {
	Items         []*LiveRow
	Total         *int64
	AggregateRows []LiveAggregateRow
	Status        LiveStatus
	Err           *SdkError
	At            *LiveWatermark
	Pending       bool
	index         *liveIndex
}

func (s *LiveSnapshot) ByID() map[string]*LiveRow {
	if s.index == nil {
		return buildLiveIndex(s.Items)
	}
	return s.index.public()
}

func (s *LiveSnapshot) Row(id string) (*LiveRow, bool) {
	if s.index == nil {
		row, ok := buildLiveIndex(s.Items)[id]
		return row, ok
	}
	return s.index.lookup(id)
}

type liveOverlayResult struct {
	Items   []*LiveRow
	Pending bool
}

type liveOverlay interface {
	Fold(store *liveStore, server []*LiveRow) liveOverlayResult
}

type liveOverlayMemo struct {
	Base      *LiveRow
	Mutations []any
	Result    *LiveRow
}

type liveStoreOptions struct {
	Name       string
	Collection string
	Kind       LiveQueryKind
	Overlay    liveOverlay
	OnClose    func(*liveStore)
	Owner      any
}

type liveNode struct {
	id       string
	row      *LiveRow
	hash     string
	pos      int
	detached bool
}

type liveListener struct {
	fn   func()
	mu   sync.Mutex
	ch   chan struct{}
	done bool
}

func (l *liveListener) signal() {
	l.mu.Lock()
	if !l.done {
		select {
		case l.ch <- struct{}{}:
		default:
		}
	}
	l.mu.Unlock()
}

func (l *liveListener) stop() {
	if l.ch == nil {
		return
	}
	l.mu.Lock()
	if !l.done {
		l.done = true
		close(l.ch)
	}
	l.mu.Unlock()
}

var emptyLiveItems = make([]*LiveRow, 0)

type liveStore struct {
	name       string
	collection string
	kind       LiveQueryKind
	owner      any
	overlay    liveOverlay
	onClose    func(*liveStore)
	memo       map[string]liveOverlayMemo

	snapshot   atomic.Pointer[LiveSnapshot]
	closed     atomic.Bool
	lmu        sync.Mutex
	listeners  atomic.Pointer[[]*liveListener]
	lclosed    bool
	mu         sync.Mutex
	rows       map[string]*liveNode
	order      []*liveNode
	digest     string
	hasDigest  bool
	total      int64
	hasTotal   bool
	aggregates []LiveAggregateRow
	aggBuf     []byte
	aggSpans   [][2]int
	aggRaw     bool
	aggGen     uint64
	snapAggGen uint64
	status     LiveStatus
	err        *SdkError
	at         *LiveWatermark
	version    uint64
	server     []*LiveRow
	shared     bool
	touched    []string
	rebase     bool
	cellServer bool
	cell       *liveIndex
}

func newLiveStore(opts liveStoreOptions) *liveStore {
	s := &liveStore{
		name:       opts.Name,
		collection: opts.Collection,
		kind:       opts.Kind,
		owner:      opts.Owner,
		overlay:    opts.Overlay,
		onClose:    opts.OnClose,
		memo:       make(map[string]liveOverlayMemo),
		rows:       make(map[string]*liveNode),
		status:     LiveStatusConnecting,
		server:     emptyLiveItems,
		shared:     true,
		cellServer: true,
	}
	s.cell = &liveIndex{items: emptyLiveItems}
	s.snapshot.Store(&LiveSnapshot{Items: emptyLiveItems, Status: LiveStatusConnecting, index: s.cell})
	return s
}

func (s *liveStore) Name() string                     { return s.name }
func (s *liveStore) Collection() string               { return s.collection }
func (s *liveStore) Kind() LiveQueryKind              { return s.kind }
func (s *liveStore) Owner() any                       { return s.owner }
func (s *liveStore) Memo() map[string]liveOverlayMemo { return s.memo }
func (s *liveStore) Get() *LiveSnapshot               { return s.snapshot.Load() }
func (s *liveStore) Closed() bool                     { return s.closed.Load() }

func (s *liveStore) Status() LiveStatus {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.status
}

func (s *liveStore) HasSnapshot() bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.hasDigest
}

func (s *liveStore) Invalidate() {
	s.mu.Lock()
	s.invalidateLocked()
	s.mu.Unlock()
}

func (s *liveStore) invalidateLocked() {
	s.hasDigest, s.digest = false, ""
}

func (s *liveStore) Subscribe(listener func()) func() {
	if listener == nil {
		return func() {}
	}
	return s.addListener(&liveListener{fn: listener})
}

func (s *liveStore) Changes() (<-chan struct{}, func()) {
	l := &liveListener{ch: make(chan struct{}, 1)}
	return l.ch, s.addListener(l)
}

func (s *liveStore) addListener(l *liveListener) func() {
	s.lmu.Lock()
	if s.lclosed {
		s.lmu.Unlock()
		l.stop()
		return func() {}
	}
	s.storeListeners(appendListener(s.listeners.Load(), l))
	s.lmu.Unlock()
	var once sync.Once
	return func() {
		once.Do(func() {
			s.lmu.Lock()
			if current := s.listeners.Load(); current != nil {
				s.storeListeners(removeListener(*current, l))
			}
			s.lmu.Unlock()
			l.stop()
		})
	}
}

func appendListener(current *[]*liveListener, l *liveListener) []*liveListener {
	if current == nil {
		return []*liveListener{l}
	}
	next := make([]*liveListener, len(*current), len(*current)+1)
	copy(next, *current)
	return append(next, l)
}

func removeListener(current []*liveListener, l *liveListener) []*liveListener {
	for i, entry := range current {
		if entry == l {
			next := make([]*liveListener, 0, len(current)-1)
			next = append(next, current[:i]...)
			return append(next, current[i+1:]...)
		}
	}
	return current
}

func (s *liveStore) storeListeners(list []*liveListener) {
	if len(list) == 0 {
		s.listeners.Store(nil)
		return
	}
	s.listeners.Store(&list)
}

func (s *liveStore) Close() {
	if s.closed.Load() {
		return
	}
	if s.onClose != nil {
		s.onClose(s)
		return
	}
	s.MarkClosed(nil)
}

func (s *liveStore) MarkClosed(err *SdkError) {
	if s.closed.Load() {
		return
	}
	s.SetStatus(LiveStatusClosed, err)
	s.Refresh()
	s.closed.Store(true)
	s.lmu.Lock()
	s.lclosed = true
	current := s.listeners.Load()
	s.listeners.Store(nil)
	s.lmu.Unlock()
	if current != nil {
		for _, l := range *current {
			l.stop()
		}
	}
	s.mu.Lock()
	clear(s.memo)
	s.mu.Unlock()
}

func (s *liveStore) SetStatus(status LiveStatus, err *SdkError) {
	s.mu.Lock()
	if !s.closed.Load() {
		s.status = status
		s.err = err
	}
	s.mu.Unlock()
}

func (s *liveStore) ResumeEntry() (LiveResumeEntry, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if !s.hasDigest {
		return LiveResumeEntry{}, false
	}
	rows := make(map[string]string, len(s.order))
	for _, n := range s.order {
		rows[n.id] = n.hash
	}
	return LiveResumeEntry{D: s.digest, Rows: rows}, true
}

func (s *liveStore) totalPtrLocked() *int64 {
	if !s.hasTotal {
		return nil
	}
	return Ptr(s.total)
}

func (s *liveStore) verifyDigest(expected string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.digestLocked() == expected
}

func (s *liveStore) digestLocked() string {
	var out [liveDigestLen]byte
	s.digestInto(&out)
	return string(out[:])
}

func (s *liveStore) digestInto(out *[liveDigestLen]byte) {
	p := getDigestScratch()
	var total *int64
	if s.hasTotal {
		total = &s.total
	}
	b := appendDigestHeader((*p)[:0], total, len(s.order))
	for _, n := range s.order {
		b = appendDigestText(b, n.id)
		b = appendDigestText(b, n.hash)
	}
	encodeLiveDigest(b, out)
	putDigestScratch(p, b)
}

type liveNodeUndo struct {
	node *liveNode
	row  *LiveRow
	hash string
}

type liveUndo struct {
	reset      bool
	rows       map[string]*liveNode
	order      []*liveNode
	server     []*LiveRow
	shared     bool
	hasTotal   bool
	total      int64
	rebase     bool
	touchedLen int
	version    uint64
	removed    []*liveNode
	added      []string
	mutated    []liveNodeUndo
}

func (s *liveStore) applyWire(w *deltaWire, at *LiveWatermark, verify bool) liveDeltaOutcome {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.applyLocked(w, at, verify)
}

func (s *liveStore) resyncLocked() liveDeltaOutcome {
	s.invalidateLocked()
	return liveDeltaResync
}

func (s *liveStore) rollbackLocked(u *liveUndo) {
	s.version = u.version
	s.hasTotal, s.total = u.hasTotal, u.total
	s.rebase = true
	s.touched = s.touched[:0]
	s.server = u.server
	s.shared = u.shared
	if u.reset {
		s.rows = u.rows
		s.order = u.order
		s.invalidateLocked()
		return
	}
	for _, id := range u.added {
		delete(s.rows, id)
	}
	for _, n := range u.removed {
		n.detached = false
		s.rows[n.id] = n
	}
	for i := len(u.mutated) - 1; i >= 0; i-- {
		m := u.mutated[i]
		m.node.row = m.row
		m.node.hash = m.hash
		m.node.detached = false
	}
	s.order = s.order[:0]
	for i, row := range u.server {
		n := s.rows[row.ID]
		n.pos = i
		n.detached = false
		s.order = append(s.order, n)
	}
	s.invalidateLocked()
}

func (s *liveStore) applyLocked(w *deltaWire, at *LiveWatermark, verify bool) liveDeltaOutcome {
	if (w.Rm.present && !w.Rm.ok) || (w.Chg.present && !w.Chg.ok) || (w.Put.present && !w.Put.ok) || (w.Mv.present && !w.Mv.ok) {
		return s.resyncLocked()
	}
	u := liveUndo{
		reset:      bool(w.Reset),
		rows:       s.rows,
		order:      s.order,
		server:     s.server,
		shared:     s.shared,
		hasTotal:   s.hasTotal,
		total:      s.total,
		rebase:     s.rebase,
		touchedLen: len(s.touched),
		version:    s.version,
	}
	previous := s.rows
	if w.Reset {
		s.rows = make(map[string]*liveNode, len(previous))
		s.order = make([]*liveNode, 0, len(previous))
		s.server = make([]*LiveRow, 0, len(previous))
		s.shared = false
		s.rebase = true
		s.hasTotal, s.total = false, 0
	} else {
		s.shared = true
	}
	s.version++
	if w.Rm.present {
		s.remove(w.Rm.v, &u)
	}
	if w.Chg.present && !s.change(w.Chg.v, &u) {
		s.rollbackLocked(&u)
		return liveDeltaResync
	}
	if w.Put.present {
		s.put(w.Put.v, previous, &u)
	}
	if w.Mv.present && !s.move(w.Mv.v) {
		s.rollbackLocked(&u)
		return liveDeltaResync
	}
	if w.Total.present {
		s.hasTotal, s.total = w.Total.has, w.Total.v
	}
	if verify && w.D != "" && s.digestLocked() != string(w.D) {
		s.rollbackLocked(&u)
		return liveDeltaDigest
	}
	if w.Agg.ok {
		s.applyAggregatesLocked(&w.Agg)
	}
	if w.D != "" {
		s.digest, s.hasDigest = string(w.D), true
	} else if !s.hasDigest {
		s.digest, s.hasDigest = "", true
	}
	s.at = at
	return liveDeltaApplied
}

func (s *liveStore) touch(id string) {
	if s.rebase {
		return
	}
	if len(s.touched) >= liveIndexMaxEdits {
		s.rebase = true
		s.touched = s.touched[:0]
		return
	}
	s.touched = append(s.touched, id)
}

func (s *liveStore) writable() {
	if !s.shared {
		return
	}
	next := make([]*LiveRow, len(s.server), len(s.server)+8)
	copy(next, s.server)
	s.server = next
	s.shared = false
}

func (s *liveStore) position(n *liveNode) int {
	if p := n.pos; p < len(s.order) && s.order[p] == n {
		return p
	}
	for i, x := range s.order {
		if x == n {
			n.pos = i
			return i
		}
	}
	return -1
}

func (s *liveStore) cut(p int) {
	s.writable()
	s.order = slices.Delete(s.order, p, p+1)
	s.server = slices.Delete(s.server, p, p+1)
}

func (s *liveStore) place(n *liveNode, p int) {
	s.writable()
	s.order = slices.Insert(s.order, p, n)
	s.server = slices.Insert(s.server, p, n.row)
	n.pos = p
}

func (s *liveStore) remove(ids []string, u *liveUndo) {
	for _, id := range ids {
		if n, ok := s.rows[id]; ok {
			delete(s.rows, id)
			if !u.reset {
				u.removed = append(u.removed, n)
			}
			s.touch(id)
			if p := s.position(n); p >= 0 {
				s.cut(p)
			}
		}
	}
}

func (s *liveStore) setRow(n *liveNode, row *LiveRow) {
	if n.row == row {
		return
	}
	n.row = row
	s.touch(n.id)
	if p := s.position(n); p >= 0 {
		s.writable()
		s.server[p] = row
	}
}

func (s *liveStore) change(changes []liveWireChange, u *liveUndo) bool {
	for i := range changes {
		c := &changes[i]
		n, ok := s.rows[c.ID]
		if !ok {
			return false
		}
		next, ok := applyFieldOps(n.row, c.Ops)
		if !ok {
			return false
		}
		if !u.reset {
			u.mutated = append(u.mutated, liveNodeUndo{node: n, row: n.row, hash: n.hash})
		}
		s.setRow(n, next)
		n.hash = c.Hash
	}
	return true
}

func (s *liveStore) put(rows []liveWireRow, previous map[string]*liveNode, u *liveUndo) {
	for i := range rows {
		r := &rows[i]
		n, present := s.rows[r.ID]
		known := n
		if !present {
			known = previous[r.ID]
		}
		var row *LiveRow
		if known != nil && known.hash == r.H {
			row = known.row
		} else {
			row = &LiveRow{StoredDocument: StoredDocument[Document]{ID: r.ID, CreatedAt: r.CreatedAt, UpdatedAt: r.UpdatedAt, Data: r.Data}}
		}
		if present {
			if !u.reset {
				u.mutated = append(u.mutated, liveNodeUndo{node: n, row: n.row, hash: n.hash})
			}
			s.setRow(n, row)
		} else {
			n = &liveNode{id: r.ID, row: row}
			s.rows[r.ID] = n
			if !u.reset {
				u.added = append(u.added, r.ID)
			}
			s.touch(r.ID)
			s.place(n, len(s.order))
		}
		n.hash = r.H
	}
}

func (s *liveStore) move(moves []liveWireMove) bool {
	for i := range moves {
		m := &moves[i]
		n, ok := s.rows[m.ID]
		if !ok {
			return false
		}
		p := s.position(n)
		if p < 0 {
			return false
		}
		if m.AfterID == nil {
			if p != 0 {
				s.cut(p)
				s.place(n, 0)
			}
			continue
		}
		anchor, ok := s.rows[*m.AfterID]
		q := -1
		if ok && anchor != n {
			q = s.position(anchor)
		}
		if q < 0 {
			s.cut(p)
			n.detached = true
			s.rebase = true
			return false
		}
		if q+1 == p {
			continue
		}
		s.cut(p)
		if q > p {
			q--
		}
		s.place(n, q+1)
	}
	return true
}

func sameSlice(a, b []*LiveRow) bool {
	return len(a) == len(b) && (len(a) == 0 || &a[0] == &b[0])
}

func sameLiveItems(a, b []*LiveRow) bool {
	if len(a) != len(b) {
		return false
	}
	if len(a) == 0 || &a[0] == &b[0] {
		return true
	}
	for i := range a {
		if a[i] != b[i] {
			return false
		}
	}
	return true
}

func sameTotal(p *int64, has bool, v int64) bool {
	if p == nil {
		return !has
	}
	return has && *p == v
}

func (s *liveStore) Refresh() {
	if s.closed.Load() {
		return
	}
	s.mu.Lock()
	folded := liveOverlayResult{Items: s.server}
	if s.overlay != nil {
		server := s.server[:len(s.server):len(s.server)]
		s.mu.Unlock()
		folded = s.overlay.Fold(s, server)
		s.mu.Lock()
		s.shared = true
	}
	changed := s.refreshLocked(folded)
	s.mu.Unlock()
	if changed {
		s.notify()
	}
}

func (s *liveStore) refreshLocked(folded liveOverlayResult) bool {
	previous := s.snapshot.Load()
	items := folded.Items
	fromServer := sameSlice(items, s.server)
	reused := sameLiveItems(items, previous.Items)
	if reused {
		items = previous.Items
		if fromServer && !s.rebase {
			s.touched = s.touched[:0]
		}
	}
	if sameSlice(items, s.server) {
		s.shared = true
	}
	totalSame := sameTotal(previous.Total, s.hasTotal, s.total)
	if reused && totalSame && s.aggGen == s.snapAggGen && s.status == previous.Status && s.err == previous.Err && s.at == previous.At && folded.Pending == previous.Pending {
		return false
	}
	if !reused {
		if items == nil {
			items = emptyLiveItems
		}
		s.cell = s.nextCellLocked(items, fromServer)
	}
	total := previous.Total
	if !totalSame {
		total = s.totalPtrLocked()
	}
	s.snapAggGen = s.aggGen
	s.snapshot.Store(&LiveSnapshot{
		Items:         items[:len(items):len(items)],
		Total:         total,
		AggregateRows: s.aggregates,
		Status:        s.status,
		Err:           s.err,
		At:            s.at,
		Pending:       folded.Pending,
		index:         s.cell,
	})
	return true
}

func (s *liveStore) notify() {
	current := s.listeners.Load()
	if current == nil {
		return
	}
	for _, l := range *current {
		if l.ch != nil {
			l.signal()
			continue
		}
		l.fn()
	}
}
