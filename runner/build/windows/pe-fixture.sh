#!/bin/sh
write_pe() {
	perl -e '
		my ($path, @types) = @ARGV;
		my $file = "\0" x 0x400;
		substr($file, 0, 2) = "MZ";
		substr($file, 0x3c, 4) = pack("V", 0x40);
		substr($file, 0x40, 24) = pack("a4 v2 V3 v2", "PE", 0x8664, 1, 0, 0, 0, 240, 0x22);
		substr($file, 0x58, 2) = pack("v", 0x20b);
		substr($file, 0x58 + 128, 8) = pack("V2", 0x1000, 0x200);
		substr($file, 0x58 + 240, 24) = pack("a8 V4", ".rsrc", 0x200, 0x1000, 0x200, 0x200);
		my $directory = pack("V2 v4", 0, 0, 0, 0, 0, scalar @types);
		$directory .= pack("V2", $_, 0x80000000) for @types;
		substr($file, 0x200, length $directory) = $directory;
		open(my $out, ">:raw", $path) or die "$path: $!";
		print $out $file;
	' "$@"
}
