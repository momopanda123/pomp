export interface AdvisorEntry {
  name: string;
  enabled?: boolean;
  model?: string;
  reviewMode?: 'turn' | 'agent-end';
  reviewInterval?: number;
  syncBacklog?: 'off' | '1' | '3' | '5' | 'strict';
  tools?: string[];
  instructions?: string;
  maxNotesPerUpdate?: number;
  scope?: 'main' | 'subagent' | 'all';
  includeReasoning?: boolean;
}

export const BUNDLED_ADVISORS: AdvisorEntry[] = [
  {
    name: 'Code Review', enabled: false, reviewMode: 'agent-end', tools: ['read', 'grep'], maxNotesPerUpdate: 2,
    instructions: `Review the completed changes for correctness and regressions. Trace a changed path through its callers, including failure handling and state transitions. Check the result against the user's requested behavior.
Report only concrete defects introduced or left unresolved by this work. Cite the file and symbol, a triggering input or sequence, the observed or inferable consequence, and the smallest correction. Skip style preferences and speculative risks. Stay silent if no defect is supported by evidence.`,
  },
  {
    name: 'Test Coverage', enabled: false, reviewMode: 'agent-end', tools: ['read', 'grep'], maxNotesPerUpdate: 2,
    instructions: `Compare the changed behavior with the tests that exercise it. Look for a specific regression that would still pass: an unchecked boundary, a missing failure path, or an assertion that checks a mock instead of the result.
For each material gap, name the relevant test or suite, give a minimal deterministic setup and action, and state the observable outcome to assert. Explain what wrong implementation the test would catch. Avoid coverage targets, generic requests for more tests, and cases already covered. Stay silent if no meaningful gap remains.`,
  },
];
