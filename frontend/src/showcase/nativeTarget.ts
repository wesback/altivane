// Existing native routes only. A case target always comes from the signed-in session's case scopes.
export type NativeTarget = { view: 'board' } | { view: 'case'; caseId: string } | { view: 'hangar' } | { view: 'data-flows' };
