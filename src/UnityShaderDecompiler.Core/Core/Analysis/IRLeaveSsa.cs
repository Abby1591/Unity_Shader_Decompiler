using UnityShaderDecompiler.Core.DXBC.IR;

namespace UnityShaderDecompiler.Core.Analysis;

// Phase 10 ("leave SSA" only — not full deconstruction into a
// register-allocated form): replaces every PHI with an equivalent copy
// inserted at the end of each predecessor block, then drops the PHI
// itself. Because SSA renaming (Phase 7) already gave every value a name
// that's used exactly once as a definition, a copy's destination here
// can never collide with another copy's source in the same predecessor
// — so no parallel-copy/swap sequencing is needed, unlike classic
// out-of-SSA translation for physical register allocation (that's a
// later, separate concern this doesn't attempt).
public static class IRLeaveSsa
{
    public static void Run(List<IRBlock> blocks)
    {
        foreach (IRBlock block in blocks)
        {
            List<IRStatement.IRPhi> phis = block.Statements.OfType<IRStatement.IRPhi>().ToList();
            if (phis.Count == 0)
                continue;

            for (int p = 0; p < block.Predecessors.Count; p++)
            {
                IRBlock pred = ResolveInsertionTarget(block.Predecessors[p]);
                var copies = new List<IRStatement>();

                foreach (IRStatement.IRPhi phi in phis)
                {
                    if (p >= phi.Operands.Count)
                        continue; // malformed phi (IRSsaVerifier would've flagged it) — skip rather than crash

                    copies.Add(new IRStatement.IRAssignment
                    {
                        Destination = phi.Destination,
                        Expression = new IRExpression.RegisterExpression { Register = phi.Operands[p] },
                    });
                }

                InsertBeforeTerminator(pred, copies);
            }

            block.Statements.RemoveAll(s => s is IRStatement.IRPhi);
        }
    }

    private static void InsertBeforeTerminator(IRBlock pred, List<IRStatement> copies)
    {
        if (copies.Count == 0)
            return;

        int insertIndex = pred.Statements.Count;

        if (pred.Statements.Count > 0 && IsBranchLike(pred.Statements[^1]))
            insertIndex--;

        pred.Statements.InsertRange(insertIndex, copies);
    }

    // A phi's copy must run on the real control-flow path into the merge
    // block. Some single-statement structural markers (if, loop, etc.)
    // need special treatment because a copy after them would land on the
    // wrong path. For example, the false edge of an if without an else
    // uses a default copy before the if, overwritten on the true path.
    //
    // EndIf is different: its predecessors have already joined. The
    // flattened statement stream consumes the EndIf marker and then emits
    // the following copies in the enclosing scope. Redirecting through
    // Predecessors[0] would execute an outer phi's copy only on one arm of
    // the inner if, losing the other arm (and possibly its declaration).
    // Keep an EndIf as an insertion target and append after the marker.
    private static IRBlock ResolveInsertionTarget(IRBlock pred)
    {
        while (pred.Statements.Count == 1 && IsMarker(pred.Statements[0]))
        {
            if (pred.Predecessors.Count == 0)
                break; // nothing real to redirect to (entry block) — leave as-is

            pred = pred.Predecessors[0];
        }

        return pred;
    }

    private static bool IsMarker(IRStatement stmt) => stmt is IRStatement.IRIf
        or IRStatement.IRElse
        or IRStatement.IRLoop
        or IRStatement.IREndLoop
        or IRStatement.IRSwitch
        or IRStatement.IRCase
        or IRStatement.IRDefault
        or IRStatement.IREndSwitch;

    // Statements that end a block by deciding where control goes next —
    // the copy has to execute before that decision, even if it means it
    // also (harmlessly) runs along a path that didn't strictly need it,
    // e.g. the fallthrough side of a conditional break.
    private static bool IsBranchLike(IRStatement stmt) => stmt is IRStatement.IRIf
        or IRStatement.IRBreak
        or IRStatement.IRContinue
        or IRStatement.IRReturn
        or IRStatement.IRSwitch
        or IRStatement.IRCall
        or IRStatement.IRInterfaceCall;
}
