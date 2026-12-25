// Computes the undo of an old change and the change back to an old text. No DOM and no network.
import { ChangeSet, Text } from "../lib/codemirror.js";

const toText = (string) => Text.of(string.split("\n"));

// Puts changes that follow each other together, in pairs, so that no long chain builds up.
function composeAll(sets, length) {
  if (sets.length === 0) {
    return ChangeSet.empty(length);
  }

  let level = sets;
  while (level.length > 1) {
    const next = [];
    for (let i = 0; i < level.length; i += 2) {
      next.push(i + 1 < level.length ? level[i].compose(level[i + 1]) : level[i]);
    }

    level = next;
  }

  return level[0];
}

export function textsOf({ text, from, to, updates }) {
  const done = composeAll(updates.slice(0, to - from).map((one) => ChangeSet.fromJSON(one)), text.length);
  return { before: text, after: done.apply(toText(text)).toString() };
}

export function undoChange({ text, from, to, updates, pending }) {
  const before = toText(text);
  const sets = updates.map((one) => ChangeSet.fromJSON(one));
  const done = composeAll(sets.slice(0, to - from), before.length);
  const after = done.apply(before);
  const following = [...sets.slice(to - from), ...pending];
  const later = composeAll(following, after.length);

  const passages = []; // [fromA, toA) of the old text became [fromB, toB)
  done.iterChanges((fromA, toA, fromB, toB) => passages.push({ fromA, toA, fromB, toB }));
  const restored = restoredDeletions(passages, before, following);
  const kept = survivors(later);
  const specs = passages
    .filter((one, index) => (one.toB > one.fromB ? kept(one.fromB, one.toB) : !restored.has(index)))
    .map((one) => ({ from: one.fromB, to: one.toB, insert: before.slice(one.fromA, one.toA) }));

  const result = ChangeSet.of(specs, after.length).map(later);
  const current = later.apply(after);
  return result.apply(current).eq(current) ? null : result;
}

// Tells whether anything of [from, to) is left after the changes. Ask with rising ranges.
function survivors(changes) {
  const gaps = [];
  changes.iterGaps((posA, posB, length) => gaps.push({ from: posA, to: posA + length }));
  let index = 0;
  return (from, to) => {
    while (index < gaps.length && gaps[index].to <= from) {
      index++;
    }

    return index < gaps.length && gaps[index].from < to;
  };
}

// The first index of the rising numbers that is not below the value.
function lowerBound(numbers, value) {
  let low = 0;
  let high = numbers.length;
  while (low < high) {
    const middle = (low + high) >> 1;
    if (numbers[middle] < value) {
      low = middle + 1;
    } else {
      high = middle;
    }
  }

  return low;
}

// Moves rising positions through a change. Only those inside the changed part need mapPos.
function move(positions, change, assoc) {
  let first = Infinity;
  let last = -1;
  change.iterChangedRanges((fromA, toA) => {
    first = Math.min(first, fromA);
    last = Math.max(last, toA);
  });
  const delta = change.newLength - change.length;
  for (let i = lowerBound(positions, first); i < positions.length; i++) {
    positions[i] = positions[i] > last ? positions[i] + delta : change.mapPos(positions[i], assoc);
  }
}

// The indexes of the passages that only deleted and whose text was inserted again at that
// place by one of the following changes and is still there.
function restoredDeletions(passages, before, following) {
  const removed = []; // the passages with old text, in order
  passages.forEach((one, index) => {
    if (one.toA > one.fromA) {
      removed.push({ index, only: one.fromB === one.toB, old: before.sliceString(one.fromA, one.toA), found: 0 });
    }
  });
  if (!removed.some((one) => one.only)) {
    return new Set();
  }

  // Where each passage is now, as a range that takes in what others typed there.
  const low = removed.map((one) => passages[one.index].fromB);
  const high = removed.map((one) => passages[one.index].toB);
  let matches = []; // inserted pieces that brought deleted text back

  for (const change of following) {
    matches = matches.filter((match) => {
      let deleted = false;
      change.iterChangedRanges((fromA, toA) => {
        deleted ||= fromA < match.to && toA > match.from && toA > fromA;
      });
      if (deleted) {
        for (const one of match.passages) {
          one.found--;
        }

        return false;
      }

      match.from = change.mapPos(match.from, 1);
      match.to = change.mapPos(match.to, -1);
      return true;
    });

    change.iterChanges((fromA, toA, fromB, toB, inserted) => {
      if (inserted.length === 0) {
        return;
      }

      const near = [];
      for (let i = lowerBound(high, fromA); i < removed.length && low[i] <= toA; i++) {
        near.push(removed[i]);
      }

      // Passages still missing come first: equal deletions at one place each need their own copy.
      // A further copy of text that is back counts too, because the earlier one may be deleted.
      const piece = inserted.toString();
      let found = partsOf(piece, near.filter((one) => one.found === 0));
      if (found.length === 0) {
        found = partsOf(piece, near.sort((a, b) => a.found - b.found));
      }

      if (found.length > 0) {
        for (const one of found) {
          one.found++;
        }

        matches.push({ from: fromB, to: toB, passages: found });
      }
    });

    move(low, change, -1);
    move(high, change, 1);
  }

  return new Set(removed.filter((one) => one.only && one.found > 0).map((one) => one.index));
}

// The passages that only deleted and whose texts, perhaps together with other old texts and in
// their order, make exactly this piece. Deletions that ended up at one place come back in one.
function partsOf(piece, near) {
  const reached = new Map([[0, []]]); // length of the piece that is explained → passages that only deleted
  for (const one of near) {
    for (const [length, used] of [...reached]) {
      if (piece.startsWith(one.old, length)) {
        const end = length + one.old.length;
        const next = one.only ? [...used, one] : used;
        if (!reached.has(end) || reached.get(end).length < next.length) {
          reached.set(end, next);
        }
      }
    }
  }

  return reached.get(piece.length) ?? [];
}

const isHighSurrogate = (code) => code >= 0xd800 && code <= 0xdbff;
const isLowSurrogate = (code) => code >= 0xdc00 && code <= 0xdfff;

export function replaceChange(current, target) {
  if (current === target) {
    return null;
  }

  const shorter = Math.min(current.length, target.length);
  let start = 0;
  while (start < shorter && current[start] === target[start]) {
    start++;
  }

  if (start > 0 && isHighSurrogate(current.charCodeAt(start - 1))) {
    start--;
  }

  let end = 0; // length of the common end
  while (end < shorter - start && current[current.length - 1 - end] === target[target.length - 1 - end]) {
    end++;
  }

  if (end > 0 && isLowSurrogate(current.charCodeAt(current.length - end))) {
    end--;
  }

  return ChangeSet.of(
    { from: start, to: current.length - end, insert: target.slice(start, target.length - end) },
    current.length,
  );
}
