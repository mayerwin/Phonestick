package main

import (
	"bufio"
	"encoding/binary"
	"io"
	"sync"
)

// The PC answers an open that creates a file at once, with a handle of its own (an alias),
// and sends the writes that follow without waiting for the phone's real handle: a small
// file then costs one round trip (its write, confirmed as always) instead of two.
//
// This proxy between the PC and the SFTP server puts the real handle in place of the alias.
// The PC announces an alias with a packet of its own, before the open:
// type 250, string alias, uint32 id of the open. Requests on the alias that arrive before
// the open is answered wait here (the phone answers its own open at once). If the open
// fails, each of them is answered with the same failure.
const typeAlias = 250

// typePing (with an id) is answered at once with the same packet: the PC checks that the
// link still carries anything while it waits for an answer (a link can stall without ending).
const typePing = 251

type aliasState struct {
	real    string
	waiting [][]byte
	failed  []byte // the open's STATUS payload after the id (code, message, language)
}

type aliasProxy struct {
	mu      sync.Mutex
	toSrv   *feed
	toPC    io.Writer
	outMu   *sync.Mutex
	byAlias map[string]*aliasState
	byOpen  map[uint32]string
}

// handleAt is where a request's handle string starts, for the requests that carry one.
func handleAt(p []byte) int {
	if len(p) < 13 {
		return -1
	}
	switch p[4] {
	case 4, 5, 6, 8, 10, 12: // close, read, write, fstat, fsetstat, readdir
		return 9
	case 200: // extended: name, then the handle for the ones that take one
		n := int(binary.BigEndian.Uint32(p[9:]))
		if 13+n > len(p) {
			return -1
		}
		name := string(p[13 : 13+n])
		if name == "fsync@openssh.com" || name == "fstatvfs@openssh.com" {
			return 13 + n
		}
	}
	return -1
}

func str(p []byte, o int) (string, int) {
	if o+4 > len(p) {
		return "", -1
	}
	n := int(binary.BigEndian.Uint32(p[o:]))
	if o+4+n > len(p) {
		return "", -1
	}
	return string(p[o+4 : o+4+n]), o + 4 + n
}

func withHandle(p []byte, at int, h string) []byte {
	_, end := str(p, at)
	q := make([]byte, 0, len(p)-(end-at)+4+len(h))
	q = append(q, p[:at]...)
	var l [4]byte
	binary.BigEndian.PutUint32(l[:], uint32(len(h)))
	q = append(q, l[:]...)
	q = append(q, h...)
	q = append(q, p[end:]...)
	binary.BigEndian.PutUint32(q[0:], uint32(len(q)-4))
	return q
}

func (a *aliasProxy) failure(p []byte, st *aliasState) {
	q := make([]byte, 9, 9+len(st.failed))
	q[4] = 101
	copy(q[5:9], p[5:9])
	q = append(q, st.failed...)
	binary.BigEndian.PutUint32(q[0:], uint32(len(q)-4))
	a.outMu.Lock()
	a.toPC.Write(q)
	a.outMu.Unlock()
}

// up copies the PC's requests to the server, putting real handles in place of aliases.
func (a *aliasProxy) up(in io.Reader) error {
	r := bufio.NewReaderSize(in, 1<<16)
	var lenBuf [4]byte
	for {
		if _, err := io.ReadFull(r, lenBuf[:]); err != nil {
			return err
		}
		n := binary.BigEndian.Uint32(lenBuf[:])
		if n < 1 || n > 1<<24 {
			return io.ErrUnexpectedEOF
		}
		p := make([]byte, 4+n)
		copy(p, lenBuf[:])
		if _, err := io.ReadFull(r, p[4:]); err != nil {
			return err
		}
		if p[4] == typePing && len(p) >= 9 {
			// Answered here, past the server's queue: the PC only wants to know the link is up.
			q := []byte{0, 0, 0, 5, typePing, p[5], p[6], p[7], p[8]}
			a.outMu.Lock()
			a.toPC.Write(q)
			a.outMu.Unlock()
			continue
		}
		a.mu.Lock()
		if p[4] == typeAlias {
			if alias, o := str(p, 5); o > 0 && o+4 <= len(p) {
				id := binary.BigEndian.Uint32(p[o:])
				a.byAlias[alias] = &aliasState{}
				a.byOpen[id] = alias
			}
			a.mu.Unlock()
			continue
		}
		if at := handleAt(p); at > 0 {
			if h, _ := str(p, at); h != "" {
				if st := a.byAlias[h]; st != nil {
					switch {
					case st.failed != nil:
						if p[4] == 4 {
							delete(a.byAlias, h)
						}
						a.mu.Unlock()
						a.failure(p, st)
						continue
					case st.real == "":
						st.waiting = append(st.waiting, p)
						a.mu.Unlock()
						continue
					default:
						p = withHandle(p, at, st.real)
						if p[4] == 4 {
							delete(a.byAlias, h)
						}
					}
				}
			}
		}
		a.toSrv.add(p)
		a.mu.Unlock()
		a.toSrv.waitRoom()
	}
}

// down copies the server's answers to the PC, noting the handles of aliased opens.
func (a *aliasProxy) down(from io.Reader) error {
	r := bufio.NewReaderSize(from, 1<<16)
	var lenBuf [4]byte
	for {
		if _, err := io.ReadFull(r, lenBuf[:]); err != nil {
			return err
		}
		n := binary.BigEndian.Uint32(lenBuf[:])
		p := make([]byte, 4+n)
		copy(p, lenBuf[:])
		if _, err := io.ReadFull(r, p[4:]); err != nil {
			return err
		}
		if (p[4] == 102 || p[4] == 101) && len(p) >= 9 {
			id := binary.BigEndian.Uint32(p[5:])
			a.mu.Lock()
			if alias, ok := a.byOpen[id]; ok {
				delete(a.byOpen, id)
				st := a.byAlias[alias]
				if p[4] == 102 {
					st.real, _ = str(p, 9)
					for _, w := range st.waiting {
						at := handleAt(w)
						w = withHandle(w, at, st.real)
						if w[4] == 4 {
							delete(a.byAlias, alias)
						}
						a.toSrv.add(w)
					}
				} else {
					st.failed = append([]byte(nil), p[9:]...)
					for _, w := range st.waiting {
						a.failure(w, st)
					}
				}
				st.waiting = nil
			}
			a.mu.Unlock()
		}
		a.outMu.Lock()
		_, err := a.toPC.Write(p)
		a.outMu.Unlock()
		if err != nil {
			return err
		}
	}
}

// feed queues the requests for the SFTP server in order. Adding never blocks (the answers'
// side adds too, and must never wait for the server, which may itself be waiting for its
// answers to be read); the PC's side waits only while more than feedMax bytes are queued.
type feed struct {
	mu     sync.Mutex
	cond   *sync.Cond
	q      [][]byte
	head   int // read position in q[0]
	bytes  int
	closed bool
}

const feedMax = 8 << 20

func newFeed() *feed {
	f := &feed{}
	f.cond = sync.NewCond(&f.mu)
	return f
}

func (f *feed) add(p []byte) {
	f.mu.Lock()
	f.q = append(f.q, p)
	f.bytes += len(p)
	f.cond.Broadcast()
	f.mu.Unlock()
}

func (f *feed) waitRoom() {
	f.mu.Lock()
	for f.bytes > feedMax && !f.closed {
		f.cond.Wait()
	}
	f.mu.Unlock()
}

func (f *feed) close() {
	f.mu.Lock()
	f.closed = true
	f.cond.Broadcast()
	f.mu.Unlock()
}

// Read gives the server the queued bytes in order; io.EOF once closed and empty.
func (f *feed) Read(b []byte) (int, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	for len(f.q) == 0 && !f.closed {
		f.cond.Wait()
	}
	if len(f.q) == 0 {
		return 0, io.EOF
	}
	n := copy(b, f.q[0][f.head:])
	f.head += n
	f.bytes -= n
	if f.head == len(f.q[0]) {
		f.q[0] = nil
		f.q = f.q[1:]
		f.head = 0
	}
	f.cond.Broadcast()
	return n, nil
}
