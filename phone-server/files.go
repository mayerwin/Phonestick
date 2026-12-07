package main

import (
	"crypto/rand"
	"encoding/hex"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/pkg/sftp"
	"golang.org/x/sys/unix"
)

// Writes are made to a hidden temporary file in the same folder ("tempPrefix..."), which
// replaces the real file only once complete. So the real file is always either the old one
// or the new one, never half written:
//
//   - A new file, or one written from scratch (an Explorer copy), counts as complete once
//     its final size was set (Windows sets it before copying) and every byte up to it was
//     written. If the PC goes away before closing it, it is put in place when complete,
//     else dropped: an interrupted copy leaves nothing behind, and a copy whose last write
//     arrived is kept even if its close never did. A file whose size was never set cannot
//     be told complete, so it is dropped (the app that wrote it still has its data).
//   - An existing file opened for editing is copied first and edited in the copy. If the PC
//     goes away before closing it, the copy is dropped and the file stays as before that
//     save. (Above cowLimit the copy would take too long: such a file is edited in place,
//     with an undo log, see below.)
//   - While the file is also open for reading, it is written in place instead, exactly like
//     on a USB stick: a reader that opened it earlier would otherwise keep seeing the old
//     content. Readers that open it while it is being written see the new content.
//   - An edit in place keeps an undo log outside shared storage (undo.go): the old bytes of
//     each part about to be overwritten or cut off, saved before it changes. If the PC goes
//     away before closing the file, the old bytes are written back, so the file is again as
//     it was before that save. (Only an existing file emptied by its opener while also open
//     for reading has no undo: that would mean copying it whole first.)
//
// A journal outside shared storage records the temporary files, so even if this process is
// killed outright, the next start finishes the complete ones and removes the others.
const (
	tempPrefix = ".phonestick-"
	cowLimit   = 256 << 20
	journalDir = "/data/local/tmp/phonestick-journal"
)

type pending struct {
	target  string // the real file
	temp    string // where the writes go ("" when edited in place)
	f       *os.File
	refs    int
	fresh   bool // new or truncated: its content is only what was written
	sized   bool // its final size was set (Windows does so before a copy)
	size    int64
	cov     coverage
	full    bool // fresh and every byte written (as last told to the journal)
	discard bool // removed or replaced meanwhile: dropped on close
	undo    *undo // edited in place: the old bytes, put back if the PC goes away (nil if none)
}

type files struct {
	root string
	mu   sync.Mutex
	pend map[string]*pending // by real path
	read map[string]int      // real files open for reading, by path
	jn   *journal
	down bool
}

func newFiles(root string) *files {
	return &files{root: root, pend: map[string]*pending{}, read: map[string]int{}, jn: openJournal(root)}
}

// ------------------------------------------------------------ open, write, close

type handle struct {
	fs   *files
	p    *pending
	once sync.Once
}

func (h *handle) ReadAt(b []byte, off int64) (int, error) { return h.p.f.ReadAt(b, off) }

func (h *handle) WriteAt(b []byte, off int64) (int, error) {
	if h.p.undo != nil {
		h.fs.mu.Lock()
		err := h.p.undo.save(h.p.f, off, off+int64(len(b)))
		h.fs.mu.Unlock()
		if err != nil {
			return 0, err // never change a byte that could not be put back
		}
	}
	n, err := h.p.f.WriteAt(b, off)
	if n > 0 && h.p.temp != "" {
		h.fs.mu.Lock()
		if off+int64(n) > h.p.size {
			h.p.size = off + int64(n)
		}
		if h.p.fresh {
			h.p.cov.add(off, off+int64(n))
			h.fs.noteFull(h.p)
		}
		h.fs.mu.Unlock()
	}
	return n, err
}

func (h *handle) Close() (err error) {
	h.once.Do(func() { err = h.fs.release(h.p) })
	return err
}

func (fs *files) Filewrite(r *sftp.Request) (io.WriterAt, error) { return fs.openWrite(r) }

func (fs *files) OpenFile(r *sftp.Request) (sftp.WriterAtReaderAt, error) { return fs.openWrite(r) }

func (fs *files) openWrite(r *sftp.Request) (*handle, error) {
	path := r.Filepath
	fl := r.Pflags()
	fs.mu.Lock()
	defer fs.mu.Unlock()
	if p := fs.pend[path]; p != nil {
		if fl.Creat && fl.Excl {
			return nil, os.ErrExist
		}
		if fl.Trunc {
			if err := p.f.Truncate(0); err != nil {
				return nil, err
			}
			if p.temp != "" {
				p.fresh, p.sized, p.size, p.cov = true, false, 0, coverage{}
				fs.noteFull(p)
			}
		}
		p.refs++
		return &handle{fs: fs, p: p}, nil
	}
	st, err := os.Stat(path)
	exists := err == nil
	if err != nil && !os.IsNotExist(err) {
		return nil, err
	}
	switch {
	case exists && st.IsDir():
		return nil, syscall.EISDIR
	case !exists && !fl.Creat:
		return nil, os.ErrNotExist
	case exists && fl.Creat && fl.Excl:
		return nil, os.ErrExist
	}
	fresh := !exists || fl.Trunc
	if exists && (fs.read[path] > 0 || (!fresh && st.Size() > cowLimit)) {
		flags := os.O_RDWR
		if fl.Trunc {
			flags |= os.O_TRUNC
		}
		f, err := os.OpenFile(path, flags, 0)
		if err != nil {
			return nil, err
		}
		p := &pending{target: path, f: f, refs: 1}
		if !fl.Trunc {
			if p.undo, err = newUndo(st.Size()); err != nil {
				f.Close()
				return nil, err
			}
			fs.jn.undo(p.undo.path, path)
		}
		fs.pend[path] = p
		return &handle{fs: fs, p: p}, nil
	}
	temp := filepath.Join(filepath.Dir(path), tempPrefix+randomHex()+".tmp")
	f, err := os.OpenFile(temp, os.O_RDWR|os.O_CREATE|os.O_EXCL, 0666)
	if err != nil {
		return nil, err
	}
	p := &pending{target: path, temp: temp, f: f, refs: 1, fresh: fresh}
	fs.jn.add(temp, path, fresh)
	if !fresh {
		if err := copyInto(f, path); err != nil {
			f.Close()
			os.Remove(temp)
			fs.jn.done(temp)
			return nil, err
		}
		p.size = st.Size()
	}
	fs.pend[path] = p
	return &handle{fs: fs, p: p}, nil
}

// noteFull tells the journal when a fresh file becomes (or stops being) complete. Under mu.
func (fs *files) noteFull(p *pending) {
	full := p.fresh && p.sized && p.cov.covers(p.size)
	if full != p.full {
		p.full = full
		fs.jn.full(p.temp, full)
	}
}

func (fs *files) release(p *pending) error {
	fs.mu.Lock()
	p.refs--
	if p.refs > 0 || fs.down {
		// Still open elsewhere, or the PC is gone and shutdown decides (a close racing
		// the hang-up must not put an unfinished edit in place).
		fs.mu.Unlock()
		return nil
	}
	if fs.pend[p.target] == p {
		delete(fs.pend, p.target)
	}
	fs.mu.Unlock()
	return fs.finish(p, true)
}

// finish puts the new content in place (closed normally, or a complete fresh file when the
// PC went away), or drops it.
func (fs *files) finish(p *pending, closed bool) error {
	if p.temp == "" {
		if p.undo != nil {
			if !closed && !p.discard {
				p.undo.restore(p.f)
				p.f.Sync()
			}
			p.undo.drop()
			fs.jn.done(p.undo.path)
		}
		return p.f.Close()
	}
	keep := !p.discard && (closed || (p.fresh && p.sized && p.cov.covers(p.size)))
	if !keep {
		p.f.Close()
		os.Remove(p.temp)
		fs.jn.done(p.temp)
		return nil
	}
	if err := p.f.Sync(); err != nil {
		p.f.Close()
		return err
	}
	p.f.Close()
	if err := os.Rename(p.temp, p.target); err != nil {
		return err // left in the journal: tried again at the next start
	}
	fs.jn.done(p.temp)
	return nil
}

// shutdown finishes what can be finished when the PC goes away.
func (fs *files) shutdown() {
	fs.mu.Lock()
	if fs.down {
		fs.mu.Unlock()
		return
	}
	fs.down = true
	list := make([]*pending, 0, len(fs.pend))
	for _, p := range fs.pend {
		list = append(list, p)
	}
	fs.pend = map[string]*pending{}
	fs.mu.Unlock()
	for _, p := range list {
		fs.finish(p, false)
	}
}

// recover finishes the work of a server that was killed outright (see journal): complete
// new files are put in place, the rest removed. A file on a card that is not there now is
// left for when it is back.
func (fs *files) recover() {
	fs.jn.sweep(func(e leftover) bool {
		if e.undo {
			if _, err := os.Stat(filepath.Dir(e.target)); err != nil {
				return false
			}
			restoreFile(e.temp, e.target)
			err := os.Remove(e.temp)
			return err == nil || os.IsNotExist(err)
		}
		if _, err := os.Stat(filepath.Dir(e.temp)); err != nil {
			return false
		}
		if e.full {
			err := os.Rename(e.temp, e.target)
			return err == nil || os.IsNotExist(err)
		}
		err := os.Remove(e.temp)
		return err == nil || os.IsNotExist(err)
	})
	// An undo log whose server was killed before it could note it in its journal (a moment
	// after creating it) is referenced nowhere: removed once old enough that no server can
	// still be about to note it.
	logs, _ := filepath.Glob(filepath.Join(journalDir, "undo-*"))
	for _, l := range logs {
		if st, err := os.Stat(l); err == nil && time.Since(st.ModTime()) > time.Hour && !fs.jn.mentions(l) {
			os.Remove(l)
		}
	}
}

// ------------------------------------------------------------ read

func (fs *files) Fileread(r *sftp.Request) (io.ReaderAt, error) {
	fs.mu.Lock()
	p := fs.pend[r.Filepath]
	fs.mu.Unlock()
	if p != nil && p.temp != "" {
		return os.Open(p.temp) // what is being written, as it is now
	}
	f, err := os.Open(r.Filepath)
	if err != nil {
		return nil, err
	}
	fs.mu.Lock()
	fs.read[r.Filepath]++
	fs.mu.Unlock()
	return &reader{File: f, fs: fs, path: r.Filepath}, nil
}

// reader is a real file open for reading, counted while open (see openWrite).
type reader struct {
	*os.File
	fs   *files
	path string
	once sync.Once
}

func (r *reader) Close() error {
	r.once.Do(func() {
		r.fs.mu.Lock()
		if r.fs.read[r.path]--; r.fs.read[r.path] <= 0 {
			delete(r.fs.read, r.path)
		}
		r.fs.mu.Unlock()
	})
	return r.File.Close()
}

// ------------------------------------------------------------ commands

func (fs *files) Filecmd(r *sftp.Request) error {
	switch r.Method {
	case "Setstat":
		return fs.setstat(r)
	case "Rename":
		return fs.rename(r.Filepath, r.Target, false)
	case "PosixRename":
		return fs.rename(r.Filepath, r.Target, true)
	case "Remove":
		return fs.remove(r.Filepath)
	case "Rmdir":
		return syscall.Rmdir(r.Filepath)
	case "Mkdir":
		return os.Mkdir(r.Filepath, 0777)
	case "Link":
		return os.Link(r.Filepath, r.Target)
	case "Symlink":
		// pkg/sftp: Filepath is what the link points to, Target the link itself.
		return os.Symlink(r.Filepath, r.Target)
	}
	return sftp.ErrSSHFxOpUnsupported
}

func (fs *files) PosixRename(r *sftp.Request) error { return fs.rename(r.Filepath, r.Target, true) }

func (fs *files) setstat(r *sftp.Request) error {
	af := r.AttrFlags()
	a := r.Attributes()
	fs.mu.Lock()
	defer fs.mu.Unlock()
	path := r.Filepath
	p := fs.pend[path]
	if p != nil {
		path = p.f.Name()
	}
	if af.Size {
		if p != nil {
			if p.undo != nil {
				if st, err := p.f.Stat(); err == nil {
					if err := p.undo.save(p.f, int64(a.Size), st.Size()); err != nil {
						return err
					}
				}
			}
			if err := p.f.Truncate(int64(a.Size)); err != nil {
				return err
			}
			if p.temp != "" {
				p.size = int64(a.Size)
				p.sized = true
				p.cov.trim(p.size)
				fs.noteFull(p)
			}
		} else if err := os.Truncate(path, int64(a.Size)); err != nil {
			return err
		}
	}
	if af.Permissions {
		os.Chmod(path, a.FileMode()&os.ModePerm) // shared storage keeps its own modes: not an error
	}
	if af.Acmodtime {
		if err := os.Chtimes(path, time.Unix(int64(a.Atime), 0), time.Unix(int64(a.Mtime), 0)); err != nil {
			return err
		}
	}
	return nil
}

func (fs *files) rename(from, to string, replace bool) error {
	fs.mu.Lock()
	defer fs.mu.Unlock()
	if !replace {
		if _, err := os.Lstat(to); err == nil || fs.pend[to] != nil {
			return os.ErrExist
		}
	}
	if q := fs.pend[to]; q != nil && (q.temp != "" || q.undo != nil) {
		// Replaced by what is moved there: its own new content would be stale, and its old
		// bytes must not be written over what replaces it.
		fs.forget(q)
		delete(fs.pend, to)
	}
	if p := fs.pend[from]; p != nil {
		// The file being written moves: its real file (if any) now, its new content on close.
		if _, err := os.Lstat(from); err == nil {
			if err := os.Rename(from, to); err != nil {
				return err
			}
		}
		delete(fs.pend, from)
		p.target = to
		fs.pend[to] = p
		if p.temp != "" {
			fs.jn.add(p.temp, to, p.fresh)
			fs.noteFullForce(p)
		}
		if p.undo != nil {
			fs.jn.undo(p.undo.path, to)
		}
		return nil
	}
	if err := os.Rename(from, to); err != nil {
		return err
	}
	// A folder moved: files being written inside it go along.
	prefix := from + "/"
	for path, p := range fs.pend {
		if !strings.HasPrefix(path, prefix) {
			continue
		}
		delete(fs.pend, path)
		p.target = to + "/" + path[len(prefix):]
		fs.pend[p.target] = p
		if p.undo != nil {
			fs.jn.undo(p.undo.path, p.target)
		}
		if p.temp != "" && strings.HasPrefix(p.temp, prefix) {
			p.temp = to + "/" + p.temp[len(prefix):]
			fs.jn.add(p.temp, p.target, p.fresh)
			fs.noteFullForce(p)
		}
	}
	return nil
}

// forget marks a file being written as removed or replaced: its new content is dropped on
// close, and an edit in place loses its undo (the file it would restore is gone). Under mu.
func (fs *files) forget(p *pending) {
	p.discard = true
	if p.undo != nil {
		fs.jn.done(p.undo.path)
	}
}

// noteFullForce writes the completeness again (after a new journal record for the file). Under mu.
func (fs *files) noteFullForce(p *pending) {
	p.full = false
	fs.noteFull(p)
}

func (fs *files) remove(path string) error {
	fs.mu.Lock()
	defer fs.mu.Unlock()
	if p := fs.pend[path]; p != nil && (p.temp != "" || p.undo != nil) {
		fs.forget(p)
		delete(fs.pend, path)
		if err := os.Remove(path); err != nil && !os.IsNotExist(err) {
			return err
		}
		return nil
	}
	return os.Remove(path)
}

func (fs *files) StatVFS(r *sftp.Request) (*sftp.StatVFS, error) {
	var s unix.Statfs_t
	if err := unix.Statfs(r.Filepath, &s); err != nil {
		return nil, err
	}
	return &sftp.StatVFS{
		Bsize: uint64(s.Bsize), Frsize: uint64(s.Frsize), Blocks: s.Blocks, Bfree: s.Bfree, Bavail: s.Bavail,
		Files: s.Files, Ffree: s.Ffree, Favail: s.Ffree, Flag: uint64(s.Flags), Namemax: uint64(s.Namelen),
	}, nil
}

// ------------------------------------------------------------ listings

type named struct {
	os.FileInfo
	name string
}

func (n named) Name() string { return n.name }

type listing []os.FileInfo

func (l listing) ListAt(out []os.FileInfo, off int64) (int, error) {
	if off >= int64(len(l)) {
		return 0, io.EOF
	}
	n := copy(out, l[off:])
	if off+int64(n) >= int64(len(l)) {
		return n, io.EOF
	}
	return n, nil
}

func (fs *files) Filelist(r *sftp.Request) (sftp.ListerAt, error) {
	switch r.Method {
	case "List":
		entries, err := os.ReadDir(r.Filepath)
		if err != nil {
			return nil, err
		}
		// Each entry's details, several at a time: on the phone's shared storage each is a
		// round trip to Android's media layer, so a folder of a thousand photos takes about a
		// second one by one and a tenth of that in parallel.
		infos := make([]os.FileInfo, len(entries))
		var wg sync.WaitGroup
		var next int64 = -1
		for w := 0; w < 16; w++ {
			wg.Add(1)
			go func() {
				defer wg.Done()
				for {
					i := int(atomic.AddInt64(&next, 1))
					if i >= len(entries) {
						return
					}
					if strings.HasPrefix(entries[i].Name(), tempPrefix) {
						continue // a file being written shows once complete
					}
					if fi, err := entries[i].Info(); err == nil {
						infos[i] = fi
					}
				}
			}()
		}
		wg.Wait()
		out := make(listing, 0, len(entries))
		for _, fi := range infos {
			if fi != nil {
				out = append(out, fi)
			}
		}
		return out, nil
	case "Stat":
		return fs.stat(r.Filepath, os.Stat)
	case "Readlink":
		t, err := os.Readlink(r.Filepath)
		if err != nil {
			return nil, err
		}
		return listing{named{nil, t}}, nil
	}
	return nil, sftp.ErrSSHFxOpUnsupported
}

func (fs *files) Lstat(r *sftp.Request) (sftp.ListerAt, error) { return fs.stat(r.Filepath, os.Lstat) }

func (fs *files) RealPath(p string) (string, error) { return filepath.Clean(p), nil }

func (fs *files) Readlink(p string) (string, error) { return os.Readlink(p) }

func (fs *files) stat(path string, st func(string) (os.FileInfo, error)) (sftp.ListerAt, error) {
	fs.mu.Lock()
	p := fs.pend[path]
	fs.mu.Unlock()
	if p != nil {
		fi, err := p.f.Stat()
		if err != nil {
			return nil, err
		}
		return listing{named{fi, filepath.Base(path)}}, nil
	}
	fi, err := st(path)
	if err != nil {
		return nil, err
	}
	return listing{fi}, nil
}

// ------------------------------------------------------------ helpers

// coverage is the set of byte ranges written so far, as sorted, separate [start, end) pairs.
type coverage struct{ r [][2]int64 }

func (c *coverage) add(s, e int64) {
	c.r = append(c.r, [2]int64{s, e})
	sort.Slice(c.r, func(i, j int) bool { return c.r[i][0] < c.r[j][0] })
	out := c.r[:1]
	for _, x := range c.r[1:] {
		last := &out[len(out)-1]
		if x[0] <= last[1] {
			if x[1] > last[1] {
				last[1] = x[1]
			}
		} else {
			out = append(out, x)
		}
	}
	c.r = out
}

func (c *coverage) trim(size int64) {
	out := c.r[:0]
	for _, x := range c.r {
		if x[0] >= size {
			continue
		}
		if x[1] > size {
			x[1] = size
		}
		out = append(out, x)
	}
	c.r = out
}

func (c *coverage) covers(size int64) bool {
	if size == 0 {
		return true
	}
	return len(c.r) > 0 && c.r[0][0] == 0 && c.r[0][1] >= size
}

func copyInto(dst *os.File, src string) error {
	in, err := os.Open(src)
	if err != nil {
		return err
	}
	defer in.Close()
	_, err = io.CopyBuffer(dst, in, make([]byte, 1<<20))
	return err
}

func randomHex() string {
	b := make([]byte, 8)
	rand.Read(b)
	return hex.EncodeToString(b)
}

// gaps returns the parts of [s, e) not covered.
func (c *coverage) gaps(s, e int64) [][2]int64 {
	var out [][2]int64
	for _, x := range c.r {
		if x[1] <= s {
			continue
		}
		if x[0] >= e {
			break
		}
		if x[0] > s {
			out = append(out, [2]int64{s, x[0]})
		}
		s = x[1]
		if s >= e {
			return out
		}
	}
	if s < e {
		out = append(out, [2]int64{s, e})
	}
	return out
}
