use strict;
use warnings;

my ($path) = @ARGV;
open(my $exe, '<:raw', $path) or exit 1;

sub bytes_at {
    my ($offset, $length) = @_;
    seek($exe, $offset, 0) or exit 1;
    my $got = read($exe, my $buffer, $length);
    exit 1 unless defined $got && $got == $length;
    return $buffer;
}

exit 1 unless bytes_at(0, 2) eq 'MZ';
my $pe = unpack('V', bytes_at(0x3c, 4));
exit 1 unless bytes_at($pe, 4) eq "PE\0\0";
my ($sections, $optional_size) = (unpack('v', bytes_at($pe + 6, 2)), unpack('v', bytes_at($pe + 20, 2)));
my $optional = $pe + 24;
my $directories = $optional + (unpack('v', bytes_at($optional, 2)) == 0x20b ? 112 : 96);
my $resources = unpack('V', bytes_at($directories + 16, 4));
exit 1 unless $resources;

for my $index (0 .. $sections - 1) {
    my $header = $optional + $optional_size + 40 * $index;
    my ($virtual_size, $virtual_address, $raw_size, $raw_offset) = unpack('V4', bytes_at($header + 8, 16));
    my $span = $virtual_size > $raw_size ? $virtual_size : $raw_size;
    next unless $resources >= $virtual_address && $resources < $virtual_address + $span;
    my $root = $raw_offset + $resources - $virtual_address;
    my ($named, $numbered) = unpack('v2', bytes_at($root + 12, 4));
    my %types = map { unpack('V', bytes_at($root + 16 + 8 * $_, 4)) => 1 } 0 .. $named + $numbered - 1;
    exit($types{3} && $types{14} ? 0 : 1);
}
exit 1;
