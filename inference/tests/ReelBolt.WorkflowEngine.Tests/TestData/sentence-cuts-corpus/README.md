# Sentence-cut corpus data

`films.json` holds the timing shapes of 14 speech films, used by `SentenceCutsCorpusTests`. Each film has the source
duration, the measured silences, the transcript segments as start time, end time and a token count, and the spans an
editor kept. The transcript words are replaced by the placeholder `w`, one per spoken token; these transcripts carry no
punctuation, so none is stored. No transcript text and no media is published here, only measurements of the recordings.

## Recordings the measurements come from (Wikimedia Commons)

| Recording | Author | Licence | Films in `films.json` |
|---|---|---|---|
| [WikipediansSpeak - Gautam John](https://commons.wikimedia.org/wiki/File:WikipediansSpeak-Gautam_John.webm) | Subhashish Panigrahi | [CC BY-SA 3.0 Unported](https://creativecommons.org/licenses/by-sa/3.0/deed.en) | F02, F05, F07, F08, F09, F13 |
| [How to make a wikilink](https://commons.wikimedia.org/wiki/File:How_to_make_a_wikilink.webm) | Psypherium | [CC BY 3.0 Unported](https://creativecommons.org/licenses/by/3.0) | F03, F06, F10, F11, F16, F18 |
| [If volunteers edit Wikipedia how can you trust it - A WIKI MINUTE 16-9](https://commons.wikimedia.org/wiki/File:If_volunteers_edit_Wikipedia_how_can_you_trust_it_%E2%80%93_A_WIKI_MINUTE_16-9.webm) | Wikimedia Foundation | [CC BY-SA 4.0 International](https://creativecommons.org/licenses/by-sa/4.0) | F12, F15 |

Wikimedia logos shown in the third recording are trademarks and are not covered by that licence. The measurements were
taken from the recordings and are shared here under the same terms as each recording (share-alike where it applies).
