#ifndef PS5VM_TRACKED_H
#define PS5VM_TRACKED_H

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

void *pcvm_malloc(size_t size);
void *pcvm_calloc(size_t count, size_t size);
void *pcvm_realloc(void *pointer, size_t size);
void pcvm_free(void *pointer);
char *pcvm_strdup(const char *text);
FILE *pcvm_fopen(const char *path, const char *mode);
int pcvm_fclose(FILE *file);
_Noreturn void pcvm_fail(void);

#define malloc pcvm_malloc
#define calloc pcvm_calloc
#define realloc pcvm_realloc
#define free pcvm_free
#define strdup pcvm_strdup
#define fopen pcvm_fopen
#define fclose pcvm_fclose
#define abort() pcvm_fail()
#define exit(code) pcvm_fail()

#endif
