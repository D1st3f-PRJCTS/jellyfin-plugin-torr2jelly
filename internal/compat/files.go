package compat

import (
	"sort"
	"strings"

	"github.com/anacrolix/torrent/metainfo"
)

// FileStat is one entry of TorrServer's "file_stats" (and of the files list kept in "data").
type FileStat struct {
	Id     int    `json:"id,omitempty"`
	Path   string `json:"path,omitempty"`
	Length int64  `json:"length,omitempty"`
}

// File is a FileStat together with where the file lies in the v1 layout of the torrent.
type File struct {
	FileStat
	// Offset of the file in the torrent's v1 byte stream.
	Offset int64
}

// Files numbers the files of a torrent exactly as TorrServer does for /stream?index= and for
// file_stats: the v1 file list of the info dictionary (padding files included, as the 2019
// anacrolix fork used by TorrServer lists them), each path being the torrent name followed by the
// path components, joined by "/", with the UTF-8 variants preferred; then sorted with NaturalLess
// (sort.Slice over the list in info order) and numbered from 1.
func Files(info *metainfo.Info) []File {
	if info == nil {
		return nil
	}
	name := info.Name
	if info.NameUtf8 != "" {
		name = info.NameUtf8
	}
	var files []File
	if len(info.Files) == 0 {
		files = []File{{FileStat: FileStat{Path: name, Length: info.Length}}}
	} else {
		files = make([]File, 0, len(info.Files))
		var off int64
		for _, fi := range info.Files {
			comps := fi.Path
			if len(fi.PathUtf8) != 0 {
				comps = fi.PathUtf8
			}
			path := strings.Join(append([]string{name}, comps...), "/")
			files = append(files, File{FileStat: FileStat{Path: path, Length: fi.Length}, Offset: off})
			off += fi.Length
		}
	}
	sort.Slice(files, func(i, j int) bool { return NaturalLess(files[i].Path, files[j].Path) })
	for i := range files {
		files[i].Id = i + 1
	}
	return files
}

// Stats returns the FileStat part of files.
func Stats(files []File) []FileStat {
	if len(files) == 0 {
		return nil
	}
	out := make([]FileStat, len(files))
	for i, f := range files {
		out[i] = f.FileStat
	}
	return out
}

// FilesData is the JSON TorrServer stores in a torrent's "data" when it saves the torrent without
// data of its own: {"TorrServer":{"Files":[...]}}. The plugin reads the files from it for torrents
// that are not active.
type FilesData struct {
	TorrServer struct {
		Files []FileStat `json:"Files"`
	} `json:"TorrServer"`
}
