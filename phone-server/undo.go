package main

import (
	"encoding/binary"
	"io"
	"os"
	"path/filepath"
)

// undo is the undo log of a file edited in place (see files.go): the file's size when opened,
// then the old bytes of each part before it was first overwritten or cut off, as records of
// offset (8 bytes), length (4 bytes) and the bytes. Only bytes the file had when opened are
// saved, each at most once. Writing the old bytes back and cutting the file to its old size
// gives the file as it was.
//
// The log lives in journalDir, outside shared storage. Its records are written before the
// file changes; a killed server's page cache still reaches storage, so the next start can
// apply it (restoreFile).
type undo struct {
	path  string
	f     *os.File
	size  int64    // the file's size when opened
	saved coverage // parts of [0, size) already saved
	buf   []byte
}

func newUndo(size int64) (*undo, error) {
	os.MkdirAll(journalDir, 0700)
	path := filepath.Join(journalDir, "undo-"+randomHex())
	f, err := os.OpenFile(path, os.O_RDWR|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return nil, err
	}
	var h [8]byte
	binary.LittleEndian.PutUint64(h[:], uint64(size))
	if _, err := f.Write(h[:]); err != nil {
		f.Close()
		os.Remove(path)
		return nil, err
	}
	return &undo{path: path, f: f, size: size}, nil
}

// save keeps the old bytes of [s, e) of file that are not saved yet, before they change.
func (u *undo) save(file *os.File, s, e int64) error {
	if e > u.size {
		e = u.size
	}
	for _, g := range u.saved.gaps(s, e) {
		for at := g[0]; at < g[1]; {
			n := g[1] - at
			if n > 1<<20 {
				n = 1 << 20
			}
			if int64(cap(u.buf)) < 12+n {
				u.buf = make([]byte, 12+n)
			}
			b := u.buf[:12+n]
			got, err := file.ReadAt(b[12:], at)
			if err != nil && err != io.EOF {
				return err
			}
			if got == 0 {
				break // the file is already shorter here: nothing left to save
			}
			binary.LittleEndian.PutUint64(b[0:], uint64(at))
			binary.LittleEndian.PutUint32(b[8:], uint32(got))
			if _, err := u.f.Write(b[:12+got]); err != nil {
				return err
			}
			u.saved.add(at, at+int64(got))
			at += int64(got)
		}
	}
	return nil
}

// restore writes the old bytes back into file and gives it its old size.
func (u *undo) restore(file *os.File) error { return apply(u.f, file) }

func (u *undo) drop() {
	u.f.Close()
	os.Remove(u.path)
}

// restoreFile applies the undo log at path to target (a killed server's edit, at the next start).
func restoreFile(path, target string) error {
	log, err := os.Open(path)
	if err != nil {
		return err
	}
	defer log.Close()
	f, err := os.OpenFile(target, os.O_RDWR, 0)
	if err != nil {
		return err
	}
	defer f.Close()
	if err := apply(log, f); err != nil {
		return err
	}
	return f.Sync()
}

func apply(log *os.File, file *os.File) error {
	var h [12]byte
	if _, err := log.ReadAt(h[:8], 0); err != nil {
		return err
	}
	size := int64(binary.LittleEndian.Uint64(h[:8]))
	at := int64(8)
	var buf []byte
	for {
		if _, err := log.ReadAt(h[:], at); err != nil {
			break // end of the log (a record cut short was never followed by its change)
		}
		off := int64(binary.LittleEndian.Uint64(h[:8]))
		n := int64(binary.LittleEndian.Uint32(h[8:]))
		if int64(cap(buf)) < n {
			buf = make([]byte, n)
		}
		if got, _ := log.ReadAt(buf[:n], at+12); int64(got) < n {
			break
		}
		if _, err := file.WriteAt(buf[:n], off); err != nil {
			return err
		}
		at += 12 + n
	}
	return file.Truncate(size)
}
