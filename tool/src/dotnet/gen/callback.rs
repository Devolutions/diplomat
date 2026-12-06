use askama::Template;

use super::DotnetPrimitives;

/// The C# glue for one `impl Fn` / `impl FnMut` parameter: the function Rust
/// calls, which finds the caller's delegate and runs it. Every callback
/// parameter gets its own, since each has its own signature.
#[derive(Template)]
#[template(path = "dotnet/callback.cs.jinja", escape = "none")]
pub(crate) struct DotnetCallback {
    pub(super) namespace: String,
    /// `Callback_{method ABI name}_{parameter}`, the name the C backend gives
    /// the same callback.
    pub(crate) name: String,
    /// The delegate the caller passes, such as `Func<int, int>`.
    pub(super) delegate_type: String,
    /// `None` when the callback returns nothing.
    pub(super) ok: Option<CallbackValue>,
    pub(super) params: Vec<DotnetCallbackParam>,
}

pub(crate) struct DotnetCallbackParam {
    /// The parameter as Rust passes it: `int arg0`, `Raw.Point arg1`, `Raw.MyString* arg0`.
    pub(super) raw_decl: String,
    /// The same value as the delegate takes it: `arg0`, `Point.FromFFI(arg1)`, `managedArg0`.
    pub(super) managed_expr: String,
    /// True when the native delegate / `Invoke` signature or conversion uses raw pointers.
    pub(super) needs_unsafe: bool,
    /// Present for borrowed opaque parameters (`&T` / `&mut T`), which must be
    /// invalidated in a `finally` block as soon as the callback returns.
    pub(super) scoped_borrow: Option<ScopedOpaqueBorrow>,
    /// Present for owned opaque parameters (`Box<T>` / `Option<Box<T>>`), which
    /// are wrapped into locals before any slice/string conversion so an
    /// exception in another parameter cannot leak Rust-owned memory.
    pub(super) owned_opaque: Option<OwnedOpaqueParam>,
}

pub(crate) struct OwnedOpaqueParam {
    pub(super) wrapper_type: String,
    pub(super) managed_var: String,
    pub(super) raw_var: String,
    pub(super) raw_name: String,
    pub(super) is_optional: bool,
}

pub(crate) struct ScopedOpaqueBorrow {
    pub(super) wrapper_type: String,
    pub(super) managed_var: String,
    pub(super) handle_var: String,
    pub(super) raw_name: String,
    pub(super) wrapper_kind: &'static str,
    pub(super) is_optional: bool,
}

#[derive(Clone)]
pub(crate) enum CallbackValue {
    Primitive(DotnetPrimitives),
    Enum(String),
    Struct(String),
}

impl CallbackValue {
    pub(super) fn managed_type(&self) -> String {
        match self {
            Self::Primitive(p) => p.to_string(),
            Self::Enum(name) | Self::Struct(name) => name.clone(),
        }
    }

    fn raw_type(&self) -> String {
        match self {
            Self::Struct(name) => format!("Raw.{name}"),
            Self::Primitive(_) | Self::Enum(_) => self.managed_type(),
        }
    }

    fn to_raw_expr(&self, expr: &str) -> String {
        match self {
            Self::Struct(_) => format!("{expr}.AsFFI()"),
            Self::Primitive(_) | Self::Enum(_) => expr.to_string(),
        }
    }
}

impl DotnetCallback {
    fn needs_unsafe(&self) -> bool {
        self.params.iter().any(|p| p.needs_unsafe)
    }

    fn scoped_borrows(&self) -> Vec<&ScopedOpaqueBorrow> {
        self.params
            .iter()
            .filter_map(|p| p.scoped_borrow.as_ref())
            .collect()
    }

    fn owned_opaques(&self) -> Vec<&OwnedOpaqueParam> {
        self.params
            .iter()
            .filter_map(|p| p.owned_opaque.as_ref())
            .collect()
    }

    fn raw_return_type(&self) -> String {
        match &self.ok {
            Some(value) => value.raw_type(),
            None => "void".to_string(),
        }
    }

    fn returns_bool(&self) -> bool {
        matches!(&self.ok, Some(CallbackValue::Primitive(p)) if p.is_bool())
    }

    fn raw_params(&self) -> String {
        self.params
            .iter()
            .map(|param| format!(", {}", param.raw_decl))
            .collect()
    }

    fn invoke_expr(&self) -> String {
        let managed_args: Vec<&str> = self
            .params
            .iter()
            .map(|p| p.managed_expr.as_str())
            .collect();
        format!(
            "(({})GCHandle.FromIntPtr(data).Target!)({})",
            self.delegate_type,
            managed_args.join(", ")
        )
    }

    fn call_statement(&self) -> String {
        let call = self.invoke_expr();
        match &self.ok {
            None => format!("{call};"),
            Some(value) => format!("return {};", value.to_raw_expr(&call)),
        }
    }
}
