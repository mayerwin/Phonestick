// psftp: the file server Phonestick runs on the phone, through adb, while a drive is mounted.
//
// It speaks SFTP on stdin and stdout and serves the real files of one folder (the phone's
// shared storage, or its SD card) with the adb shell's rights. It opens no port.
//
// Writes never leave a damaged file behind (see files.go): a file being written goes to a
// hidden temporary file next to it, which replaces the real one only once complete.
//
// "psftp watch FOLDER" instead reports changes in the folders named on its stdin (see
// watch.go), so the PC can show new photos at once. "psftp fetch FOLDER" reads parts of
// files the PC asks for, many at once (fetch.go).
package main

import (
	"io"
	"log"
	"os"
	"os/signal"
	"sync"
	"syscall"

	"github.com/pkg/sftp"
)

func main() {
	log.SetFlags(0)
	if len(os.Args) == 3 && os.Args[1] == "watch" {
		watch(os.Args[2], os.Stdin, os.Stdout)
		return
	}
	if len(os.Args) == 3 && os.Args[1] == "fetch" {
		fetch(os.Args[2], os.Stdin, os.Stdout)
		return
	}
	if len(os.Args) != 2 {
		log.Fatal("usage: psftp FOLDER | psftp watch FOLDER | psftp fetch FOLDER")
	}
	root := os.Args[1]
	if err := os.Chdir(root); err != nil {
		log.Fatal(err)
	}
	fs := newFiles(root)
	fs.recover()

	// The PC went away (adb closes the shell: hangup) or asked us to stop: finish what can be
	// finished, drop the rest, then leave.
	sig := make(chan os.Signal, 1)
	signal.Notify(sig, syscall.SIGHUP, syscall.SIGTERM, syscall.SIGINT, syscall.SIGPIPE)
	go func() {
		<-sig
		fs.shutdown()
		os.Exit(0)
	}()

	// Between the PC and the server: aliased handles (alias.go).
	toSrv := newFeed()
	fromSrv, srvOut := io.Pipe()
	proxy := &aliasProxy{toSrv: toSrv, toPC: os.Stdout, outMu: &sync.Mutex{},
		byAlias: map[string]*aliasState{}, byOpen: map[uint32]string{}}
	go func() { proxy.up(os.Stdin); toSrv.close() }()
	downDone := make(chan struct{})
	go func() { proxy.down(fromSrv); close(downDone) }()
	stdio := struct {
		io.Reader
		io.WriteCloser
	}{toSrv, srvOut}
	server := sftp.NewRequestServer(stdio, sftp.Handlers{FileGet: fs, FilePut: fs, FileCmd: fs, FileList: fs},
		sftp.WithStartDirectory(root))
	err := server.Serve()
	srvOut.Close()
	<-downDone
	fs.shutdown()
	if err != nil && err != io.EOF {
		log.Fatal(err)
	}
}
