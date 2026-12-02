// Run with `npm test`. The shared "generate again?" rules: when a confirmation is needed, how saved links are
// counted, and the plain-words detail line. No API or AI provider is involved.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { ArtifactRelationship } from '../src/api/types.ts';
import { countLinked, existingCountText, needsRegenerateConfirm, REGENERATE_QUESTION } from '../src/lib/regenerateConfirm.ts';

const link = (id: string, type: number, isOutgoing = false): ArtifactRelationship => ({
  relatedArtifactId: id, relatedArtifactCode: id, relatedArtifactTitle: id, relatedArtifactType: type, relationshipType: 0, isOutgoing,
});

test('a confirmation is needed only when saved artifacts exist', () => {
  assert.equal(needsRegenerateConfirm(0), false);
  assert.equal(needsRegenerateConfirm(null), false);
  assert.equal(needsRegenerateConfirm(undefined), false);
  assert.equal(needsRegenerateConfirm(1), true);
  assert.equal(needsRegenerateConfirm(42), true);
});

test('linked artifacts are counted by type, once each, in either direction', () => {
  const rels = [link('tc1', 10), link('tc2', 10, true), link('tc1', 10, true), link('us1', 3)];
  assert.equal(countLinked(rels, 10), 2);
  assert.equal(countLinked(rels, 3), 1);
  assert.equal(countLinked(rels, 4), 0);
  assert.equal(countLinked(null, 10), 0);
});

test('the detail line and question are plain words', () => {
  assert.equal(existingCountText(1, ['user story', 'user stories']), '1 user story already exists.');
  assert.equal(existingCountText(3, ['user story', 'user stories']), '3 user stories already exist.');
  assert.equal(REGENERATE_QUESTION, 'Artifacts have already been generated for this stage. Do you want to generate them again?');
});
