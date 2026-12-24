// Builds the SYNTHETIC "V2" Nurse Route fixture from the real stored V1 text and its recorded extraction response.
// It is NOT the real extended SRS (not available yet): it applies a fixed, documented set of edits so the version
// comparison can be measured against a known answer (SrsVersionComparisonFixtureTests).
//
//   node make-v2-fixture.mjs      (from this folder) -> nurse-route.v2-fixture.srs.txt, nurse-route.v2-fixture.response.json
//
// Every edit is applied to BOTH the text (which keeps the PDF's line wraps) and the response (unwrapped originalText
// and evidence), so the server's verbatim checks still verify each item against the V2 text.
import { readFileSync, writeFileSync } from 'node:fs';

const text0 = readFileSync('nurse-route.srs.txt', 'utf8').replace(/\r\n/g, '\n');
const response = JSON.parse(readFileSync('nurse-route.v6-response.json', 'utf8'));
let text = text0;

// A phrase, matched across the PDF's line wraps.
const loose = (phrase) => new RegExp(phrase.split(/\s+/).map((w) => w.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('\\s+'));
function replaceInText(from, to) {
  const re = loose(from);
  if (!re.test(text)) throw new Error(`not in text: ${from}`);
  text = text.replace(re, to);
}
const lists = () => [response.functionalRequirements, response.nonFunctionalRequirements, response.statedAcceptanceCriteria];
const find = (id) => lists().flat().find((x) => x.originalId === id) ?? (() => { throw new Error(`not in response: ${id}`); })();
function rewrite(id, from, to) {
  replaceInText(from, to);
  const item = find(id);
  if (!item.originalText.includes(from)) throw new Error(`not in originalText of ${id}: ${from}`);
  item.originalText = item.originalText.replace(from, to);
  if (item.description) item.description = item.description.replace(from, to);
  if (item.expectedResult) item.expectedResult = item.expectedResult.replace(from, to);
  item.evidence = [{ from: 'srs', quote: item.originalText, sourceId: item.originalId, ref: null }];
}

// 1. Reworded, same meaning (expected: Unchanged).
rewrite('GUI-SH-02', 'and list only Visit', 'and show only Visit');
// 2. Modified FR: a number changes.
rewrite('GUI-PG-01', 'at most 15 rows a page', 'at most 25 rows a page');
// 3. Modified NFR: its target changes.
rewrite('GUI-NF-03', '(15 rows a page', '(25 rows a page');
find('GUI-NF-03').targetValue = find('GUI-NF-03').targetValue?.replace('15', '25') ?? null;
// 4. Modified AC: a clause is added.
rewrite('AC-05', 'places the patient first;', 'places the patient first and alerts the nurse;');

// 5. Renumbered, same words (expected: Unchanged, ID changed - needs confirmation).
replaceInText('GUI-MP-03 A Nurses legend', 'GUI-MP-11 A Nurses legend');
{
  const item = find('GUI-MP-03');
  item.originalId = 'GUI-MP-11';
  item.sourceIds = ['GUI-MP-11'];
  item.evidence = [{ from: 'srs', quote: item.originalText, sourceId: 'GUI-MP-11', ref: null }];
  // A renumbering updates the references to the ID too (the acceptance criteria's Covers cells).
  for (const [from, to] of [['GUI-VS-07, GUI-MP-03–04', 'GUI-VS-07, GUI-MP-04, 11'], ['GUI-MP-03, GUI-NF-05', 'GUI-MP-11, GUI-NF-05']]) {
    if (!text.includes(from)) throw new Error(`covers: ${from}`);
    text = text.replace(from, to);
    for (const ac of response.statedAcceptanceCriteria.filter((a) => a.covers === from)) {
      ac.covers = to;
      ac.coversSourceIds = (ac.coversSourceIds ?? []).map((id) => (id === 'GUI-MP-03' ? 'GUI-MP-11' : id));
    }
  }
}

// 6. Removed.
{
  const re = /GUI-RP-09 Saved schedules mode[\s\S]*?the times are as saved\.\nM\n/;
  if (!re.test(text)) throw new Error('GUI-RP-09 block');
  text = text.replace(re, '');
  response.functionalRequirements = response.functionalRequirements.filter((x) => x.originalId !== 'GUI-RP-09');
}

// 7. Uncertain: GUI-VS-14 is replaced by GUI-VS-16, which shares part of its wording under a new ID.
{
  const re = /GUI-VS-14 Every action that changes the plan shall confirm\nwith a toast, e\.g\. "All visits re-planned\nautomatically\."\nS\n/;
  if (!re.test(text)) throw new Error('GUI-VS-14 block');
  const v16 = 'Every action that changes the plan shall confirm with a toast and offer Undo for ten seconds.';
  text = text.replace(re, `GUI-VS-16 Every action that changes the plan shall confirm\nwith a toast and offer Undo for ten seconds.\nS\n`);
  const item = find('GUI-VS-14');
  Object.assign(item, {
    originalId: 'GUI-VS-16', originalText: v16, description: v16, expectedResult: v16, sourceIds: ['GUI-VS-16'],
    title: 'Plan changes confirm with a toast and Undo', evidence: [{ from: 'srs', quote: v16, sourceId: 'GUI-VS-16', ref: null }],
  });
}

// 8. New requirements: two FRs in a new Route Planner subsection, one NFR, one acceptance criterion.
{
  const ro1 = "The Route Planner shall propose the shortest visiting order for the selected nurse's visits.";
  const ro2 = 'Re-planning shall keep emergency visits first in the proposed order.';
  const anchor = /(GUI-RP-10 Save errors shall keep the route on screen and say[\s\S]*?\n[MS]\n)/;
  if (!anchor.test(text)) throw new Error('GUI-RP-10 anchor');
  text = text.replace(anchor, `$1RO-01 The Route Planner shall propose the shortest visiting\norder for the selected nurse's visits.\nM\nRO-02 Re-planning shall keep emergency visits first in the\nproposed order.\nS\n`);
  const fr = (id, t, p, title) => ({
    title, actor: 'Scheduling coordinator', priority: p === 'M' ? 'High' : 'Medium', originalId: id, originalText: t, originalPriority: p,
    description: t, preconditions: null, inputs: null, processing: null, expectedResult: t, dependencies: [], businessObjectiveCodes: [],
    sourceReferences: [], sourceIds: [id], dependsOnSourceIds: [], requirementOrigin: 'explicit', derivationNote: null, assumedClarifications: [],
    evidence: [{ from: 'srs', quote: t, sourceId: id, ref: null }],
  });
  response.functionalRequirements.push(fr('RO-01', ro1, 'M', 'Propose the shortest visiting order'), fr('RO-02', ro2, 'S', 'Keep emergencies first when re-planning'));

  const nf15 = 'Route optimisation shall return a proposed order within 3 seconds for 40 visits.';
  const nfAnchor = /(GUI-NF-14 [\s\S]*?\n)(?=AC-01 |SRS — |6\. )/;
  if (!nfAnchor.test(text)) throw new Error('GUI-NF-14 anchor');
  text = text.replace(nfAnchor, `$1GUI-NF-15 Performance Route optimisation shall return a proposed\norder within 3 seconds for 40 visits.\n`);
  response.nonFunctionalRequirements.push({
    title: 'Route optimisation response time', category: 'Performance', originalId: 'GUI-NF-15', originalText: nf15, originalPriority: null,
    originalCategory: 'Performance', description: nf15, targetValue: '3 seconds for 40 visits', targetOrigin: 'stated', sourceIds: ['GUI-NF-15'],
    requirementOrigin: 'explicit', derivationNote: null, assumedClarifications: [], evidence: [{ from: 'srs', quote: nf15, sourceId: 'GUI-NF-15', ref: null }],
  });

  const ac14 = 'Choosing Optimise order for a nurse with 6 visits shows a shorter route and keeps emergencies first.';
  const end = /\nSRS — Voice Resource Management GUI Enhancement\nPage 14 of 14\n\n?$/;
  if (!end.test(text)) throw new Error('end anchor');
  text = text.replace(end, `\nAC-14 Choosing Optimise order for a nurse with 6 visits shows\na shorter route and keeps emergencies first.\nRO-01, RO-02\nSRS — Voice Resource Management GUI Enhancement\nPage 14 of 14\n`);
  response.statedAcceptanceCriteria.push({
    title: 'Optimise order shortens the route', originalId: 'AC-14', originalText: ac14, covers: 'RO-01, RO-02', coversSourceIds: ['RO-01', 'RO-02'],
    evidence: [{ from: 'srs', quote: ac14, sourceId: 'AC-14', ref: null }],
  });
}

// 9. The model lists one requirement twice (as models do across parts): it must be staged once.
response.functionalRequirements.push(structuredClone(find('GUI-SH-01')));

// Extraction never generates: the fixture keeps the recorded suggestions in the response so the test can show they
// are ignored (AI suggestions are never staged as SRS requirements).
writeFileSync('nurse-route.v2-fixture.srs.txt', text);
writeFileSync('nurse-route.v2-fixture.response.json', JSON.stringify(response, null, 2) + '\n');
console.log(`V2 fixture: ${text.length} chars; FR ${response.functionalRequirements.length} (incl. 1 duplicate), NFR ${response.nonFunctionalRequirements.length}, AC ${response.statedAcceptanceCriteria.length}, suggestions ${response.suggestedRequirements.length}`);
