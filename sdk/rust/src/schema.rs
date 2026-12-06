use crate::enums::{CollectionMode, FieldType, OnDeleteAction};
use crate::models::{CreateCollectionRequest, FieldDefinition, IndexDefinition, RelationDefinition};

#[derive(Debug, Clone, Default, PartialEq)]
pub struct FieldSpec {
    pub field_type: FieldType,
    pub required: Option<bool>,
    pub unique: Option<bool>,
    pub ref_collection: Option<String>,
    pub on_delete: Option<OnDeleteAction>,
    pub default_value: Option<String>,
    pub searchable: Option<bool>,
    pub min: Option<f64>,
    pub max: Option<f64>,
    pub min_length: Option<i64>,
    pub max_length: Option<i64>,
    pub allowed_values: Option<Vec<String>>,
}

impl FieldSpec {
    pub fn new(field_type: FieldType) -> Self {
        Self { field_type, ..Self::default() }
    }

    pub fn text() -> Self {
        Self::new(FieldType::Text)
    }

    pub fn whole() -> Self {
        Self::new(FieldType::Whole)
    }

    pub fn real() -> Self {
        Self::new(FieldType::Real)
    }

    pub fn boolean() -> Self {
        Self::new(FieldType::Bool)
    }

    pub fn datetime() -> Self {
        Self::new(FieldType::DateTime)
    }

    pub fn json() -> Self {
        Self::new(FieldType::Json)
    }

    pub fn reference(collection: impl Into<String>) -> Self {
        Self { ref_collection: Some(collection.into()), ..Self::new(FieldType::Ref) }
    }

    pub fn required(mut self) -> Self {
        self.required = Some(true);
        self
    }

    pub fn unique(mut self) -> Self {
        self.unique = Some(true);
        self
    }

    pub fn searchable(mut self) -> Self {
        self.searchable = Some(true);
        self
    }

    pub fn on_delete(mut self, action: OnDeleteAction) -> Self {
        self.on_delete = Some(action);
        self
    }

    pub fn default_value(mut self, value: impl Into<String>) -> Self {
        self.default_value = Some(value.into());
        self
    }

    pub fn range(mut self, min: Option<f64>, max: Option<f64>) -> Self {
        self.min = min;
        self.max = max;
        self
    }

    pub fn length(mut self, min: Option<i64>, max: Option<i64>) -> Self {
        self.min_length = min;
        self.max_length = max;
        self
    }

    pub fn allowed_values<I, S>(mut self, values: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.allowed_values = Some(values.into_iter().map(Into::into).collect());
        self
    }

    pub fn to_definition(&self, name: &str) -> FieldDefinition {
        FieldDefinition {
            name: name.to_owned(),
            field_type: self.field_type,
            required: self.required,
            unique: self.unique,
            ref_collection: self.ref_collection.clone(),
            on_delete: self.on_delete,
            default_value: self.default_value.clone(),
            searchable: self.searchable,
            min: self.min,
            max: self.max,
            min_length: self.min_length,
            max_length: self.max_length,
            allowed_values: self.allowed_values.clone(),
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct RelationSpec {
    pub target_collection: String,
    pub local_field: String,
    pub target_field: Option<String>,
    pub many: Option<bool>,
}

impl RelationSpec {
    pub fn new(target_collection: impl Into<String>, local_field: impl Into<String>) -> Self {
        Self { target_collection: target_collection.into(), local_field: local_field.into(), ..Self::default() }
    }

    pub fn target_field(mut self, field: impl Into<String>) -> Self {
        self.target_field = Some(field.into());
        self
    }

    pub fn many(mut self) -> Self {
        self.many = Some(true);
        self
    }

    pub fn to_definition(&self, name: &str) -> RelationDefinition {
        RelationDefinition {
            name: name.to_owned(),
            target_collection: self.target_collection.clone(),
            local_field: self.local_field.clone(),
            target_field: self.target_field.clone(),
            many: self.many,
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct CollectionSchema {
    pub name: String,
    pub mode: CollectionMode,
    pub fields: Vec<(String, FieldSpec)>,
    pub indexes: Vec<IndexDefinition>,
    pub relations: Vec<(String, RelationSpec)>,
}

impl CollectionSchema {
    pub fn new(name: impl Into<String>, mode: CollectionMode) -> Self {
        Self { name: name.into(), mode, fields: Vec::new(), indexes: Vec::new(), relations: Vec::new() }
    }

    pub fn schemaless(name: impl Into<String>) -> Self {
        Self::new(name, CollectionMode::Schemaless)
    }

    pub fn field(mut self, name: impl Into<String>, spec: FieldSpec) -> Self {
        self.fields.push((name.into(), spec));
        self
    }

    pub fn relation(mut self, name: impl Into<String>, spec: RelationSpec) -> Self {
        self.relations.push((name.into(), spec));
        self
    }

    pub fn index<I, S>(mut self, name: impl Into<String>, fields: I, unique: bool) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.indexes.push(IndexDefinition {
            name: name.into(),
            fields: fields.into_iter().map(Into::into).collect(),
            unique: if unique { Some(true) } else { None },
        });
        self
    }

    pub fn to_create_request(&self) -> CreateCollectionRequest {
        CreateCollectionRequest {
            name: self.name.clone(),
            mode: Some(self.mode),
            fields: self.fields.iter().map(|(name, spec)| spec.to_definition(name)).collect(),
            indexes: self.indexes.clone(),
            relations: self.relations.iter().map(|(name, spec)| spec.to_definition(name)).collect(),
        }
    }
}
