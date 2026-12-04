import type { JSX } from 'react';
import type { PostMeta } from '@/lib/blog/types';

export const meta: PostMeta = {
  slug: 'reelbolt-0-5-one-timeline',
  title: 'In ReelBolt 0.5, a run ends in a timeline you can edit',
  description:
    'From version 0.5 a ReelBolt run ends in a timeline you can edit, not only a file you download. The same document a person works in is the one an assistant or a script changes.',
  date: '2026-12-03',
  tags: ['product'],
  readingMinutes: 6,
  faqs: [
    {
      q: 'Is the old way gone?',
      a: 'No. An edit the new path cannot serve yet still renders on the previous path, and you can still re-run a video as before. The timeline is a second way to finish the work.',
    },
    {
      q: 'Can I still re-run a video?',
      a: 'Yes. Re-running is unchanged, and now you can also open the result as a timeline and change it by hand.',
    },
    {
      q: 'Does an agent’s change differ from mine?',
      a: 'No. A person, an assistant in a coding tool and a script act on the same document through the same operations, with the same validation and the same revision check.',
    },
    {
      q: 'Is the editor finished?',
      a: 'No. ReelBolt is still a public alpha, and the editor is an Early preview, so some tools may move or change.',
    },
    {
      q: 'Is the preview the final picture?',
      a: 'No. The live preview is an approximation. The render is the authority, and it is what you download.',
    },
  ],
};

export default function ReelBolt05OneTimeline(): JSX.Element {
  return (
    <>
      <p>
        Until version 0.5, a ReelBolt run ended in a file. You asked for a video, waited, and downloaded
        the result. The file was the end of ReelBolt’s work and the start of yours.
      </p>

      <p>
        0.5 changes where a run stops. A run now ends in a timeline: the clips in order, the narration
        on its own track, and the effects, masks, titles and colour kept as objects you can open and
        change. You can take the film from there yourself, or keep working on it from an assistant in
        your coding tool or a script. It is still a public alpha, and the editor is an Early preview.
      </p>

      <h2 id="from-a-file-to-an-edit">From a file to an edit</h2>
      <p>
        A file is final. If the second line of narration ran long, or a title sat over someone’s face,
        your choices were to accept it or run the whole thing again. The second run gave you a different
        film, not an edit of the first one.
      </p>
      <p>
        A timeline is not final. It records what each part of the film is and where it sits, so a change
        touches the part you mean and leaves the rest alone. That is the shift in 0.5: the run produces
        work you can continue, as well as a file you can watch.
      </p>

      <h2 id="what-a-run-hands-you">What a run hands you</h2>
      <p>
        Open a finished run and choose <strong>Open in editor</strong>, and its timeline opens in the
        editor. The
        cut is there in order: every clip on a track, the narration kept apart from the picture, so you
        can trim a sentence without cutting the picture under it. Effects, masks, titles and colour
        arrive as items with their own settings, so you can change them. Nothing has to be rebuilt
        before you can work.
      </p>
      <p>
        Some items from a run do not fit the cut. When that happens, the editor tells you how many were
        left out instead of dropping them without a word.
      </p>

      <h2 id="one-document-two-hands">One document, edited two ways</h2>
      <p>
        The same timeline is what you change by hand and what an assistant in your coding tool, or a
        script, changes. Neither keeps a private copy. A person drags a clip; an assistant calls the
        editor’s own operations; both read and write the same document, and both go through the same
        validation and the same revision check.
      </p>
      <p>
        Anchors show what that means in practice. An item an assistant in your coding tool attaches to
        an anchor lands on the same frame a person snaps to, so you can pick it up and carry on by
        hand. See <a href="/docs/editor/anchors-and-snapping">Anchors, snapping and unplaced items</a>.
      </p>

      <h2 id="the-cut-changes-the-items-stay">The cut changes, the items stay</h2>
      <p>
        An anchor is a point in your footage: a shot, a word, a beat, a silence or a marker. A title or
        a sound attached to an anchor stays on that moment when the cut around it moves. If the anchor
        is cut away entirely, the item stays where you put it and is marked <strong>Unplaced</strong>.
        Nothing moves it for you, and the inspector names the anchor that is gone. Cut the anchor back
        in, and the tag clears.
      </p>
      <p>
        Snapping finds the same points. With snapping on, a clip edge, the playhead and the in and out
        marks jump to nearby anchors, and a label names the one they caught.
      </p>

      <h2 id="hiding-what-should-not-be-seen">Hiding what should not be seen</h2>
      <p>
        You can hide part of the picture without cutting the shot. Blur it, pixelate it, or cover it
        with a mask, and choose whether the effect follows the object as it moves. The effect is one
        undoable change on that clip. Read{' '}
        <a href="/docs/editor/censor-your-film">Censor part of the picture</a>.
      </p>
      <p>
        A phone, laptop or television in a clip can hold your own picture or video. Select the clip, pin
        a screen, and the content follows the tracked surface, including a curved one. The insert is an
        intent: the preview draws its corners approximately, and the render works them out exactly. See{' '}
        <a href="/docs/editor/pin-a-screen">Pin a picture to a screen</a>.
      </p>

      <h2 id="the-whole-film-in-one-place">The whole film, set in one place</h2>
      <p>
        Some settings belong to the film, not to a clip. Program fades put a fade at the start and the
        end, with picture and sound set apart, and one undo writes them. Loudness is measured against a
        target for where the film will be heard, and the faders move to match. Output fit decides
        whether a clip that does not match the frame is letterboxed, cropped or stretched. See{' '}
        <a href="/docs/editor/program-settings">Program settings</a>.
      </p>
      <p>
        Trimming the silences is one step. <strong>Remove silence</strong> lists the pauses the footage
        analysis measured, lets you keep a little air around the speech, and applies every cut at once.
        One undo brings the whole trim back, sound included. See{' '}
        <a href="/docs/editor/trim-the-silences">Trim the silences</a>.
      </p>

      <h2 id="from-a-script-the-same-timeline">From a script, the same timeline</h2>
      <p>
        The timeline has a public API, so a script can do what you do in the editor: create a timeline,
        read it, change it, render it and download the film. Every call uses the same validation, the
        same revision check and the same credits as the dashboard. If someone else saved a newer
        version, the change is refused and the answer names the revision to start from, rather than
        overwriting their work. See{' '}
        <a href="/docs/api/timelines">Edit timelines</a>.
      </p>

      <h2 id="what-this-does-not-change">What this does not change</h2>
      <p>
        ReelBolt is still a public alpha, and the editor is an Early preview, so some tools may move or
        change. The live preview is an approximation, and the render is the authority.
      </p>
      <p>
        A timeline made from a film that hides part of the picture cannot carry that hiding over. That
        stretch is left empty, with its sound kept, and listed as a censored stretch. The editor never
        shows the uncensored picture in its place. A run that blurs or pixelates a tracked object is
        refused by name when a timeline is made from it, because the timeline would show the picture
        without the blur.
      </p>
      <p>
        Some edits do not have a timeline form yet. Those still render on the previous path, unchanged,
        and re-running works as it always has. The timeline is another way to finish the work, not a
        replacement for the one you already use.
      </p>

      <h2 id="where-to-start">Where to start</h2>
      <p>
        Open a finished run and choose <strong>Open in editor</strong>, then change one thing: trim a
        line of
        narration, move a title onto an anchor, or hide a face with a blur. If you would rather start
        from nothing, make a blank timeline and place a few clips yourself. The{' '}
        <a href="/docs/editor">timeline editor guide</a> walks through the editor page by page, and{' '}
        <a href="/docs/editor/anchors-and-snapping">Anchors, snapping and unplaced items</a> explains
        what keeps an item on its moment when the cut around it changes.
      </p>
    </>
  );
}
