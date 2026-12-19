using System.Diagnostics.CodeAnalysis;

namespace TerraScale.Sdk;

public static class OutcomeExtensions
{
    extension(InsertDocumentOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            StoredDocument => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out StoredDocument? value, out ApiFailure failure)
        {
            if (outcome is StoredDocument success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<StoredDocument, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                StoredDocument success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(GetDocumentOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            StoredDocument => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out StoredDocument? value, out ApiFailure failure)
        {
            if (outcome is StoredDocument success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<StoredDocument, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                StoredDocument success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(UpdateDocumentOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            StoredDocument => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out StoredDocument? value, out ApiFailure failure)
        {
            if (outcome is StoredDocument success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<StoredDocument, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                StoredDocument success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(UpsertDocumentOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            StoredDocument => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out StoredDocument? value, out ApiFailure failure)
        {
            if (outcome is StoredDocument success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<StoredDocument, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                StoredDocument success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(DeleteDocumentOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            DeletedResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out DeletedResponse? value, out ApiFailure failure)
        {
            if (outcome is DeletedResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<DeletedResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                DeletedResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(QueryDocumentsOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            QueryResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out QueryResponse? value, out ApiFailure failure)
        {
            if (outcome is QueryResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<QueryResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                QueryResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(SearchDocumentsOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            QueryResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out QueryResponse? value, out ApiFailure failure)
        {
            if (outcome is QueryResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<QueryResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                QueryResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(VectorSearchOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            VectorSearchResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out VectorSearchResponse? value, out ApiFailure failure)
        {
            if (outcome is VectorSearchResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<VectorSearchResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                VectorSearchResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(AggregateDocumentsOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            AggregateResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out AggregateResponse? value, out ApiFailure failure)
        {
            if (outcome is AggregateResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<AggregateResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                AggregateResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(CommitTransactionOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TransactionResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TransactionResponse? value, out ApiFailure failure)
        {
            if (outcome is TransactionResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TransactionResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TransactionResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(BulkWriteOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            BulkWriteResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out BulkWriteResponse? value, out ApiFailure failure)
        {
            if (outcome is BulkWriteResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<BulkWriteResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                BulkWriteResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(BulkInsertOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            BulkInsertResponse => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out BulkInsertResponse? value, out ApiFailure failure)
        {
            if (outcome is BulkInsertResponse success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<BulkInsertResponse, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                BulkInsertResponse success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(CountDocumentsOutcome outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            long => null,
            ApiFailure failure => failure,
        };

        public bool TryGet(out long value, out ApiFailure failure)
        {
            if (outcome is long success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<long, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                long success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(InsertTypedDocumentOutcome<T> outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TypedDocument<T> => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TypedDocument<T>? value, out ApiFailure failure)
        {
            if (outcome is TypedDocument<T> success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TypedDocument<T>, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedDocument<T> success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(GetTypedDocumentOutcome<T> outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TypedDocument<T> => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TypedDocument<T>? value, out ApiFailure failure)
        {
            if (outcome is TypedDocument<T> success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TypedDocument<T>, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedDocument<T> success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(UpdateTypedDocumentOutcome<T> outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TypedDocument<T> => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TypedDocument<T>? value, out ApiFailure failure)
        {
            if (outcome is TypedDocument<T> success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TypedDocument<T>, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedDocument<T> success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(UpsertTypedDocumentOutcome<T> outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TypedDocument<T> => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TypedDocument<T>? value, out ApiFailure failure)
        {
            if (outcome is TypedDocument<T> success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TypedDocument<T>, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedDocument<T> success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(QueryTypedDocumentsOutcome<T> outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TypedQueryPage<T> => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TypedQueryPage<T>? value, out ApiFailure failure)
        {
            if (outcome is TypedQueryPage<T> success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TypedQueryPage<T>, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedQueryPage<T> success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(BulkInsertTypedDocumentsOutcome<T> outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TypedBulkInsertResponse<T> => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TypedBulkInsertResponse<T>? value, out ApiFailure failure)
        {
            if (outcome is TypedBulkInsertResponse<T> success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TypedBulkInsertResponse<T>, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedBulkInsertResponse<T> success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(SearchTypedDocumentsOutcome<T> outcome)
    {
        public bool IsSuccess => outcome.Failure is null;

        public ApiFailure? Failure => outcome switch
        {
            TypedQueryPage<T> => null,
            ApiFailure failure => failure,
        };

        public bool TryGet([NotNullWhen(true)] out TypedQueryPage<T>? value, out ApiFailure failure)
        {
            if (outcome is TypedQueryPage<T> success)
            {
                value = success;
                failure = default;
                return true;
            }
            value = default;
            failure = outcome.Failure.GetValueOrDefault();
            return false;
        }

        public TResult Match<TResult>(Func<TypedQueryPage<T>, TResult> onSuccess, Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onSuccess);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedQueryPage<T> success => onSuccess(success),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension(FirstDocumentOutcome outcome)
    {
        public bool IsFound => outcome switch
        {
            StoredDocument => true,
            NoDocumentFound => false,
            ApiFailure => false,
        };

        public ApiFailure? Failure => outcome switch
        {
            StoredDocument => null,
            NoDocumentFound => null,
            ApiFailure failure => failure,
        };

        public TResult Match<TResult>(
            Func<StoredDocument, TResult> onFound,
            Func<NoDocumentFound, TResult> onMissing,
            Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onFound);
            ArgumentNullException.ThrowIfNull(onMissing);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                StoredDocument found => onFound(found),
                NoDocumentFound missing => onMissing(missing),
                ApiFailure failure => onFailure(failure),
            };
        }
    }

    extension<T>(FirstTypedDocumentOutcome<T> outcome)
    {
        public bool IsFound => outcome switch
        {
            TypedDocument<T> => true,
            NoDocumentFound => false,
            ApiFailure => false,
        };

        public ApiFailure? Failure => outcome switch
        {
            TypedDocument<T> => null,
            NoDocumentFound => null,
            ApiFailure failure => failure,
        };

        public TResult Match<TResult>(
            Func<TypedDocument<T>, TResult> onFound,
            Func<NoDocumentFound, TResult> onMissing,
            Func<ApiFailure, TResult> onFailure)
        {
            ArgumentNullException.ThrowIfNull(onFound);
            ArgumentNullException.ThrowIfNull(onMissing);
            ArgumentNullException.ThrowIfNull(onFailure);
            return outcome switch
            {
                TypedDocument<T> found => onFound(found),
                NoDocumentFound missing => onMissing(missing),
                ApiFailure failure => onFailure(failure),
            };
        }
    }
}
