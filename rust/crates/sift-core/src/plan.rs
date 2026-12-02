//! Query planning: which chunks can possibly contain a match.
//!
//! A query is reduced to a conjunction (CNF) of *clauses*; each clause is a set
//! of alternative literal strings of which at least one must occur in every
//! match. Each alternative is turned into dictionary lookups (see DESIGN.md);
//! the candidate chunks are the intersection over clauses of the union over
//! alternatives of the intersection over tokens of the union of postings.
//! The result is always a superset of the chunks that really contain a match.

use crate::error::{Error, Result};
use crate::index::Index;
use crate::matcher::QuerySpec;
use crate::postings::BitSet;
use crate::tokenize::{token_spans, CLASS_ASCII, MAX_TOKEN};
use regex_syntax::hir::{Class, Hir, HirKind};
use std::collections::BTreeSet;

/// One alternative literal. `left`/`right`: the literal is known to start / end
/// at a word boundary of the searched text (whole-word queries).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Alt {
    pub bytes: Vec<u8>,
    pub left: bool,
    pub right: bool,
}

/// Conjunction of clauses; empty = nothing usable (scan everything).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Needs {
    pub clauses: Vec<Vec<Alt>>,
}

const MAX_ALTS: usize = 32;
const MAX_CLASS: u32 = 16;

enum Node {
    /// The node matches exactly one of these strings.
    Exact(Vec<Vec<u8>>),
    /// Every match contains one alternative of each clause.
    Cnf(Vec<Vec<Vec<u8>>>),
}

/// Value of a clause for the planner: the smallest over its alternatives of the
/// longest token inside the alternative (0 = some alternative has no token).
pub fn clause_score(alts: &[Vec<u8>]) -> usize {
    alts.iter()
        .map(|a| {
            token_spans(a)
                .iter()
                .map(|&(s, e, _)| e - s)
                .max()
                .unwrap_or(0)
        })
        .min()
        .unwrap_or(0)
}

fn lower(mut v: Vec<u8>) -> Vec<u8> {
    v.make_ascii_lowercase();
    v
}

fn flush(cur: &mut Option<Vec<Vec<u8>>>, cnf: &mut Vec<Vec<Vec<u8>>>) {
    if let Some(c) = cur.take() {
        if !c.is_empty() && c.iter().all(|a| !a.is_empty()) {
            cnf.push(c);
        }
    }
}

fn best_clause(c: Vec<Vec<Vec<u8>>>) -> Option<Vec<Vec<u8>>> {
    c.into_iter().max_by_key(|cl| clause_score(cl))
}

fn req(h: &Hir) -> Node {
    match h.kind() {
        HirKind::Empty | HirKind::Look(_) => Node::Exact(vec![vec![]]),
        HirKind::Literal(l) => Node::Exact(vec![lower(l.0.to_vec())]),
        HirKind::Class(Class::Unicode(c)) => {
            let total: u32 = c
                .iter()
                .map(|r| r.end() as u32 - r.start() as u32 + 1)
                .sum();
            if total > MAX_CLASS || total == 0 {
                return Node::Cnf(vec![]);
            }
            let mut set = BTreeSet::new();
            for r in c.iter() {
                for cp in r.start() as u32..=r.end() as u32 {
                    if let Some(ch) = char::from_u32(cp) {
                        let ch = ch.to_ascii_lowercase();
                        let mut b = [0u8; 4];
                        set.insert(ch.encode_utf8(&mut b).as_bytes().to_vec());
                    }
                }
            }
            Node::Exact(set.into_iter().collect())
        }
        HirKind::Class(Class::Bytes(c)) => {
            let total: u32 = c
                .iter()
                .map(|r| u32::from(r.end()) - u32::from(r.start()) + 1)
                .sum();
            if total > MAX_CLASS || total == 0 || c.iter().any(|r| r.end() >= 0x80) {
                return Node::Cnf(vec![]);
            }
            let mut set = BTreeSet::new();
            for r in c.iter() {
                for b in r.start()..=r.end() {
                    set.insert(vec![b.to_ascii_lowercase()]);
                }
            }
            Node::Exact(set.into_iter().collect())
        }
        HirKind::Repetition(r) => {
            if r.min == 0 {
                return Node::Cnf(vec![]);
            }
            let n = req(&r.sub);
            if r.min == 1 && r.max == Some(1) {
                return n;
            }
            match n {
                Node::Exact(s) => {
                    if s.iter().any(|a| a.is_empty()) {
                        Node::Cnf(vec![])
                    } else {
                        Node::Cnf(vec![s])
                    }
                }
                c => c,
            }
        }
        HirKind::Capture(c) => req(&c.sub),
        HirKind::Concat(v) => {
            let mut cur: Option<Vec<Vec<u8>>> = None;
            let mut cnf: Vec<Vec<Vec<u8>>> = Vec::new();
            let mut all_exact = true;
            for child in v {
                match req(child) {
                    Node::Exact(s) => match cur.take() {
                        None => cur = Some(s),
                        Some(c) => {
                            if c.len() * s.len() > MAX_ALTS {
                                all_exact = false;
                                cur = Some(c);
                                flush(&mut cur, &mut cnf);
                                cur = Some(s);
                            } else {
                                let mut x = Vec::with_capacity(c.len() * s.len());
                                for a in &c {
                                    for b in &s {
                                        let mut j = a.clone();
                                        j.extend_from_slice(b);
                                        x.push(j);
                                    }
                                }
                                cur = Some(x);
                            }
                        }
                    },
                    Node::Cnf(c) => {
                        all_exact = false;
                        flush(&mut cur, &mut cnf);
                        cnf.extend(c);
                    }
                }
            }
            if all_exact {
                Node::Exact(cur.unwrap_or_else(|| vec![vec![]]))
            } else {
                flush(&mut cur, &mut cnf);
                Node::Cnf(cnf)
            }
        }
        HirKind::Alternation(v) => {
            let nodes: Vec<Node> = v.iter().map(req).collect();
            let all_exact = nodes.iter().all(|n| matches!(n, Node::Exact(_)));
            let mut union: Vec<Vec<u8>> = Vec::new();
            for n in nodes {
                let alts = match n {
                    Node::Exact(s) => s,
                    Node::Cnf(c) => match best_clause(c) {
                        Some(cl) => cl,
                        None => return Node::Cnf(vec![]),
                    },
                };
                for a in alts {
                    if !union.contains(&a) {
                        union.push(a);
                    }
                }
                if union.len() > MAX_ALTS {
                    return Node::Cnf(vec![]);
                }
            }
            if all_exact {
                Node::Exact(union)
            } else if union.iter().any(|a| a.is_empty()) {
                Node::Cnf(vec![])
            } else {
                Node::Cnf(vec![union])
            }
        }
    }
}

/// Derive the planning requirements of a query.
pub fn needs(spec: &QuerySpec) -> Result<Needs> {
    if spec.query.is_empty() {
        return Err(Error::Query("Empty search".into()));
    }
    if !spec.regex && (spec.case || spec.query.is_ascii()) {
        let mut bytes = spec.query.as_bytes().to_vec();
        bytes.make_ascii_lowercase();
        return Ok(Needs {
            clauses: vec![vec![Alt {
                bytes,
                left: spec.word,
                right: spec.word,
            }]],
        });
    }
    let src = if spec.regex {
        spec.query.clone()
    } else {
        regex::escape(&spec.query)
    };
    let hir = regex_syntax::ParserBuilder::new()
        .case_insensitive(!spec.case)
        .build()
        .parse(&src)
        .map_err(|e| Error::Query(format!("invalid regex: {e}")))?;
    let clauses = match req(&hir) {
        Node::Exact(s) => {
            if s.is_empty() || s.iter().any(|a| a.is_empty()) {
                vec![]
            } else {
                vec![s]
            }
        }
        Node::Cnf(c) => c,
    };
    Ok(Needs {
        clauses: clauses
            .into_iter()
            .map(|cl| {
                cl.into_iter()
                    .map(|bytes| Alt {
                        bytes,
                        left: false,
                        right: false,
                    })
                    .collect()
            })
            .collect(),
    })
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Kind {
    Exact,
    Prefix,
    Suffix,
    Substring,
}

struct TokQ<'a> {
    bytes: &'a [u8],
    kind: Kind,
}

/// Chunks that can contain the alternative; `None` = no usable token.
fn alt_set(index: &Index, alt: &Alt, light: bool) -> Option<BitSet> {
    let spans = token_spans(&alt.bytes);
    if spans.is_empty() {
        return None;
    }
    let len = alt.bytes.len();
    let mut toks: Vec<TokQ> = spans
        .iter()
        .map(|&(s, e, class)| {
            let left = s > 0 || (alt.left && class == CLASS_ASCII);
            let right = e < len || (alt.right && class == CLASS_ASCII);
            let kind = match (left, right) {
                (true, true) => Kind::Exact,
                (true, false) => Kind::Prefix,
                (false, true) => Kind::Suffix,
                (false, false) => Kind::Substring,
            };
            TokQ {
                bytes: &alt.bytes[s..e],
                kind,
            }
        })
        .collect();
    toks.sort_by(|a, b| {
        let ka = if a.kind == Kind::Suffix {
            Kind::Substring
        } else {
            a.kind
        };
        let kb = if b.kind == Kind::Suffix {
            Kind::Substring
        } else {
            b.kind
        };
        ka.cmp(&kb).then(b.bytes.len().cmp(&a.bytes.len()))
    });
    let n = index.n_chunks();
    let mut acc: Option<BitSet> = None;
    for t in &toks {
        if let Some(a) = &acc {
            if a.is_empty() {
                break;
            }
            // A superset is always sound: once few candidates remain, skip the
            // expensive dictionary scans.
            if light && a.count() <= 32 && t.kind >= Kind::Suffix {
                continue;
            }
        }
        let mut set = BitSet::new(n);
        let long_too = t.kind != Kind::Exact || t.bytes.len() > MAX_TOKEN;
        if t.bytes.len() <= MAX_TOKEN {
            let ids: Vec<u32> = match t.kind {
                Kind::Exact => index.lookup_exact(t.bytes).into_iter().collect(),
                Kind::Prefix => index.lookup_prefix(t.bytes),
                Kind::Suffix => index.lookup_scan(t.bytes, true),
                Kind::Substring => index.lookup_scan(t.bytes, false),
            };
            for id in ids {
                index.postings(id as usize).or_into(&mut set);
            }
        }
        if long_too {
            for c in index.long_chunks() {
                if (c as usize) < n {
                    set.set(c as usize);
                }
            }
        }
        match &mut acc {
            None => acc = Some(set),
            Some(a) => a.and_with(&set),
        }
    }
    acc
}

fn clause_set(index: &Index, clause: &[Alt], light: bool) -> Option<BitSet> {
    let mut union: Option<BitSet> = None;
    for alt in clause {
        let s = alt_set(index, alt, light)?;
        match &mut union {
            None => union = Some(s),
            Some(u) => u.or_with(&s),
        }
    }
    union
}

/// Candidate chunks for `needs`, or `None` when the whole index must be scanned.
pub fn candidates(index: &Index, needs: &Needs) -> Option<BitSet> {
    let mut clauses: Vec<&Vec<Alt>> = needs.clauses.iter().collect();
    // Most selective (longest token) first.
    clauses.sort_by_key(|c| {
        std::cmp::Reverse(clause_score(
            &c.iter().map(|a| a.bytes.clone()).collect::<Vec<_>>(),
        ))
    });
    let mut result: Option<BitSet> = None;
    for cl in clauses {
        if let Some(a) = &result {
            if a.is_empty() {
                break;
            }
        }
        let light = result.is_some();
        if let Some(s) = clause_set(index, cl, light) {
            match &mut result {
                None => result = Some(s),
                Some(r) => r.and_with(&s),
            }
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    fn spec(q: &str, case: bool, word: bool, regex: bool) -> QuerySpec {
        QuerySpec {
            query: q.into(),
            case,
            word,
            regex,
        }
    }

    fn alts(n: &Needs) -> Vec<Vec<String>> {
        n.clauses
            .iter()
            .map(|c| {
                c.iter()
                    .map(|a| String::from_utf8(a.bytes.clone()).unwrap())
                    .collect()
            })
            .collect()
    }

    #[test]
    fn literal_needs() {
        let n = needs(&spec("Foo.Bar(", false, false, false)).unwrap();
        assert_eq!(alts(&n), vec![vec!["foo.bar("]]);
        let n = needs(&spec("x", true, true, false)).unwrap();
        assert!(n.clauses[0][0].left && n.clauses[0][0].right);
    }

    #[test]
    fn empty_query_is_error() {
        assert!(needs(&spec("", false, false, false)).is_err());
    }

    #[test]
    fn regex_prefix_literal() {
        let n = needs(&spec(r"Find\w+\(\d+\)", true, false, true)).unwrap();
        let a = alts(&n);
        assert!(a.contains(&vec!["find".to_string()]));
        assert!(a.contains(&vec!["(".to_string()]));
    }

    #[test]
    fn regex_alternation() {
        let n = needs(&spec("foo|bar", true, false, true)).unwrap();
        let a = alts(&n);
        assert_eq!(a.len(), 1);
        let mut x = a[0].clone();
        x.sort();
        assert_eq!(x, vec!["bar", "foo"]);
    }

    #[test]
    fn regex_optional_part_not_required() {
        let n = needs(&spec("colou?r", true, false, true)).unwrap();
        let a = alts(&n);
        assert!(a.contains(&vec!["colo".to_string()]));
        assert!(a.contains(&vec!["r".to_string()]));
        let n = needs(&spec("(abc)?", true, false, true)).unwrap();
        assert!(n.clauses.is_empty());
        let n = needs(&spec(".*", true, false, true)).unwrap();
        assert!(n.clauses.is_empty());
    }

    #[test]
    fn regex_case_insensitive_expands_to_lower() {
        let n = needs(&spec("Hello", false, false, true)).unwrap();
        let a = alts(&n);
        assert!(a.iter().any(|c| c.contains(&"hello".to_string())));
    }

    #[test]
    fn non_ascii_ci_literal_uses_regex_folding() {
        let n = needs(&spec("é", false, false, false)).unwrap();
        let a = alts(&n);
        assert_eq!(a.len(), 1);
        assert!(a[0].contains(&"é".to_string()) && a[0].contains(&"É".to_string()));
    }

    #[test]
    fn alternation_with_unusable_branch_gives_nothing() {
        let n = needs(&spec(r"foo|\d+", true, false, true)).unwrap();
        assert!(n.clauses.is_empty());
    }

    #[test]
    fn bad_regex() {
        assert!(matches!(
            needs(&spec("(", true, false, true)),
            Err(Error::Query(_))
        ));
    }

    #[test]
    fn clause_scores() {
        assert_eq!(clause_score(&[b"abc".to_vec(), b"x".to_vec()]), 1);
        assert_eq!(clause_score(&[b"->".to_vec()]), 0);
        assert_eq!(clause_score(&[b"foo.barbaz".to_vec()]), 6);
    }
}
